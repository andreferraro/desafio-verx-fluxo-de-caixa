# Arquitetura

## C4 · Nível 1: contexto

```mermaid
flowchart LR
    merchant["Lojista via cliente HTTP [Pessoa]"]
    cash["Fluxo de caixa diário [Sistema]"]
    idp["Provedor de identidade OAuth2 [Sistema externo, no alvo]"]
    merchant -->|"Registra e consulta lançamentos; consulta saldo"| cash
    merchant -->|"Obtém access token no alvo"| idp
    cash -->|"Obtém chaves públicas para verificar JWT no alvo"| idp
```

## C4 · Nível 2: containers

```mermaid
flowchart LR
    user["Lojista via cliente HTTP"]
    subgraph system["Fluxo de caixa diário"]
      direction LR
      edge["API Gateway [no alvo]"]
      ledger["API de Lançamentos [C# / ASP.NET Core]"]
      ldb[("PostgreSQL Lançamentos")]
      worker["Relay de Lançamentos [worker .NET]"]
      cons["API de Consolidado [C# / ASP.NET Core]"]
      cdb[("PostgreSQL Consolidado")]
    end
    user -->|"HTTPS + access token"| edge
    edge -->|"Registra e consulta movimentos"| ledger
    edge -->|"Consulta saldo"| cons
    ledger -->|"INSERT lançamento + outbox"| ldb
    worker -->|"Busca pendentes e registra confirmação"| ldb
    worker -->|"Evento HTTP v1; mTLS no alvo"| cons
    cons -->|"Lê saldos e atualiza projeção + inbox"| cdb
```

No Compose, o cliente usa as portas locais 8081 e 8082 no lugar do gateway, e o relay autentica por uma credencial própria de teste. O relay pertence ao domínio de Lançamentos.

## Caminho crítico e recuperação

```mermaid
sequenceDiagram
    participant C as Cliente
    participant L as Lançamentos
    participant BD as Banco Lançamentos
    participant W as Relay
    participant R as Consolidado
    participant P as Banco Consolidado
    C->>L: POST lançamento + chave idempotente
    L->>BD: Commit do lançamento e da outbox
    BD-->>L: Commit concluído
    L-->>C: 201 com identificador
    W->>BD: Reserva item e libera locks antes da rede
    W->>R: Envia evento com ID estável
    alt Consolidador indisponível ou resposta perdida
      W->>BD: Adia tentativa; evento permanece
    else Evento recebido
      R->>P: Deduplica na inbox e agrega em uma transação
      P-->>R: Commit concluído ou evento já processado
      R-->>W: 204
      W->>BD: Marca entrega confirmada
    end
```

A outbox guarda o identificador do lançamento imutável e os dados de entrega. O relay reserva lotes com `FOR UPDATE SKIP LOCKED` em uma transação curta, concluída antes da chamada HTTP. A reserva dura 15 s. O `lease_token` impede uma tentativa atrasada de sobrescrever o estado de uma nova reserva. Se o processo cair, a concessão expira e o evento volta a ser elegível. Reenvios usam espera crescente, com variação e limite de 30 s. Apenas o HTTP 204 confirma a entrega.

A inbox garante um único efeito por evento, inclusive se a resposta ao relay se perder após o commit. Durante a queda do Consolidado, Lançamentos continua enquanto seu banco tiver espaço; a projeção fica atrasada.

## Topologia e estratégia de deployment do alvo

```mermaid
flowchart TB
    client["Cliente do lojista"]
    cognito["Cognito User Pool / OAuth2"]
    api["API Gateway REST regional + AWS WAF"]
    subgraph VPC["VPC privada em duas zonas de disponibilidade"]
      link["VPC Link V2"]
      alb["ALB interno: 443 gateway e 8443 relay com mTLS"]
      ledger["ECS Fargate: Lançamentos"]
      relay["ECS Fargate: Relay"]
      report["ECS Fargate: Consolidado"]
      ld[("RDS PostgreSQL Multi-AZ · Lançamentos")]
      cd[("RDS PostgreSQL Multi-AZ · Consolidado")]
    end
    client -->|"OAuth2"| cognito
    client -->|"HTTPS + JWT"| api
    api -->|"Obtém chaves para validar o token"| cognito
    api --> link --> alb
    alb -->|"Rotas públicas de lançamentos"| ledger
    alb -->|"Consulta autorizada ou evento autenticado"| report
    ledger -->|"TLS"| ld
    relay -->|"TLS"| ld
    relay -->|"HTTPS mTLS :8443"| alb
    report -->|"TLS"| cd
```

- **Rede e disponibilidade.** VPC Link V2 liga API Gateway ao ALB interno. Os três processos escalam e são implantados de forma independente. Cada serviço Fargate começa com duas tarefas em zonas diferentes; dimensionamento depende de um teste de carga no alvo. Bancos RDS Multi-AZ separados em rede privada, com backup e restauração pontual. Regras de rede permitem acesso de Lançamentos e relay somente ao seu banco e de Consolidado somente ao seu.
- **Entrega.** Construir imagens imutáveis no ECR, implantar primeiro em ambiente de validação e promover o mesmo digest. Rodar alterações de schema compatíveis para frente e para trás como etapa controlada, antes de substituir as tarefas. Atualização rolling com health check por serviço e circuit breaker do ECS para reverter tarefas se a nova revisão falhar. Após promover, verificar escrita, leitura e drenagem da outbox. Para mudar o evento, preparar o consumidor para aceitar a nova versão antes de promovê-la na origem. A reversão de código preserva os registros já aceitos.
- **Escala.** Aumente as réplicas se a API for o gargalo e o banco tiver margem de conexões. Limite o pool por tarefa. Escalar o relay pela idade da outbox e a leitura do Consolidado por taxa de requisições e latência. Meça o custo da consulta conforme o histórico crescer. A projeção por dia já evita recalcular cada lançamento; comece com leitura direta e reavalie cache externo com os resultados de carga.

Para implantar o alvo, substituir o autenticador de demonstração pelos validadores de JWT e identidade interna, e configurar o cliente HTTP do relay para apresentar certificado.

## Segurança corporativa

| Limite | Controle na arquitetura-alvo | Implementação local |
|---|---|---|
| Cliente → API pública | HTTPS. Cognito emite access JWT via OAuth2. Para cliente interativo, Authorization Code com PKCE. Métodos do gateway exigem escopos de leitura/escrita de lançamentos ou leitura de saldo; os serviços validam assinatura, emissor, expiração, tipo de token, cliente/audiência configurados e vínculo do principal ao lojista solicitado. | Bearer de teste amarrado a um lojista, verificado no serviço. Dois lojistas sintéticos permitem testar isolamento. |
| Proteção das APIs | WAF no estágio regional, limites de taxa e corpo, validação de entrada e erros com código e identificador. O listener 443 encaminha apenas os métodos e caminhos públicos. | Desserialização estrita, validação em C#, consultas parametrizadas e erros com código e identificador. Health e métricas escutam na mesma porta local; a porta só é publicada em loopback. |
| Relay → Consolidado | Listener privado 8443 com mTLS em modo de verificação, CA dedicada e rotação/revogação de certificados. Apenas o grupo de segurança do relay entra nessa porta; a confiança de cliente é restrita à identidade do relay. O listener só encaminha o POST interno. Identidade TLS é verificada no ALB; tarefas só recebem tráfego dos grupos previstos. | Token interno distinto dos tokens de lojistas; rede separada para relay e Consolidado. O mTLS fica no alvo. |
| Persistência | TLS com verificação de certificado nas conexões aos bancos; KMS em repouso; credenciais em Secrets Manager com rotação. Papéis distintos para API, relay e migrações, com permissões por tabela e menor privilégio. Backup criptografado e teste de restauração. | Dois bancos privados do Compose. Credenciais locais sintéticas. |

## Operação e falhas

| Sinal | Onde observar | O que fazer em caso de desvio |
|---|---|---|
| Disponibilidade e erros por rota | `/readyz` por banco local; histograma `http_request_duration_seconds` com rota, método e status em `/metrics`, via prometheus-net. No alvo, coleta privada, alarmes e painéis, incluindo respostas do gateway. | Correlacionar erro, latência e estado do banco do próprio domínio. Use a prontidão de cada serviço para rotear tráfego. |
| Atraso de projeção | Logs `relay_batch` e contagem/idade do item pendente mais antigo no banco de Lançamentos. No alvo, coletar como métrica e alertar quando o atraso crescer; usar o campo `lastProjectedAt` no retorno para indicar a atualização observada. | Verificar destino e credenciais. Se o serviço estiver fora, o relay reprocessa após o retorno. Em rejeições persistentes, corrija o contrato e preserve os eventos aceitos. |
| Capacidade e integridade | Tempo de consulta, conexões e armazenamento por banco. Logs estruturados sem tokens ou valores de lançamentos. No alvo, propagar IDs de correlação no gateway e nas chamadas privadas, revisar pendências antigas e comparar movimentos do ledger com projeção. | Ajustar capacidade ou resolver divergência pela fonte de verdade. Após restaurar o Consolidado, reprojete e concilie os eventos antes de liberar a consulta. |

Consulta local de atraso na outbox:

```sh
docker compose exec -T ledger-db psql -U ledger -d ledger -c \
  "SELECT count(*) AS pendentes, now() - min(created_at) AS idade_mais_antiga FROM ledger_outbox WHERE delivered_at IS NULL;"
```

## Restauração do Consolidado no alvo

Mantenha Lançamentos disponível e suspenda a entrega do relay e a consulta pública de saldo. Restaure inbox e totais no mesmo ponto. O RDS cria uma instância nova: aponte a conexão do Consolidado para o novo endpoint, reinicie as tarefas e verifique a prontidão antes de retomar o relay. Recoloque na fila os eventos já confirmados, preservando seus IDs. Em produção, reenvie em lotes os IDs ausentes na inbox e acompanhe a carga no banco de Lançamentos. O ensaio local usa a fila inteira:

```sql
UPDATE ledger_outbox
SET delivered_at = NULL, lease_token = NULL, next_attempt_at = now()
WHERE delivered_at IS NOT NULL;
```

Retome o relay. A inbox preserva os eventos já presentes no backup e aplica os demais. Para liberar o saldo, fixe um corte do histórico de Lançamentos e tire uma leitura consistente da inbox e dos totais. Confirme que todos os IDs do corte estão na inbox. Para cada lojista e dia, compare créditos, débitos e contagens do extrato de Lançamentos filtrado pelos IDs dessa leitura com os totais projetados. Preserve as linhas já entregues da outbox para permitir o reenvio.

Referências da arquitetura-alvo: [VPC Link V2 para REST APIs](https://docs.aws.amazon.com/apigateway/latest/developerguide/private-integration.html), [Cognito como autorizador](https://docs.aws.amazon.com/apigateway/latest/developerguide/apigateway-integrate-with-cognito.html) e [verificação mTLS no ALB](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/configuring-mtls-with-elb.html) e [restauração pontual do RDS](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/USER_PIT.html).
