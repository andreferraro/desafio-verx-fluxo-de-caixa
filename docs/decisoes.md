# Decisões arquiteturais

## ADR-01 · Dois serviços, persistência separada e entrega assíncrona

**Decisão:** Lançamentos e Consolidado têm APIs e bancos próprios. Um relay envia eventos confirmados a partir da outbox. O POST termina após o commit local.

**Alternativas:** uma chamada síncrona ao Consolidado seria direta, mas adicionaria a falha desse serviço ao caminho de escrita. Um único processo e banco reduziriam o custo inicial, mas compartilhariam recursos e acoplariam falhas e mudanças. Um broker gerenciado também separaria os domínios, mas exigiria publicação a partir de um registro durável. Outbox e relay HTTP atendem à integração entre os dois serviços.

**Trade-off:** saldo eventual, repetição de mensagens e custo de retenção/monitoramento. Ganha-se separação operacional. Duas transações atômicas, com idempotência na origem e no destino, tratam falhas intermediárias. A entrega pode se repetir; o efeito no saldo ocorre uma vez.

## ADR-02 · C#, ASP.NET Core e PostgreSQL

**Decisão:** C# no .NET 10 LTS, APIs mínimas do ASP.NET Core e SQL parametrizado com Npgsql. C# tipa os contratos; PostgreSQL garante atomicidade, unicidade e somas exatas. A API representa centavos em strings, com valores individuais em `bigint` e totais em `numeric`.

**Alternativas:** Controllers ajudam quando o conjunto de rotas é maior. Um ORM facilita o acesso a entidades. Neste caso, poucas rotas e consultas centradas em atomicidade e bloqueios favorecem APIs mínimas e SQL direto.

**Trade-off:** O código reúne só as rotas e consultas do desafio. A equipe assume a evolução explícita do schema e dos comandos SQL.

## ADR-03 · Consolidar por dia e calcular o acumulado na leitura

**Decisão:** materializar créditos, débitos e contagem do dia. Obter abertura e fechamento sobre linhas diárias por lojista, numa consulta única. Movimentos retroativos atualizam a linha daquele dia; consultas posteriores passam a incluir o ajuste na próxima leitura.

**Alternativas:** somar lançamentos brutos em toda consulta amplia I/O e acopla a leitura ao ledger. Persistir o saldo final em cada data reduz custo da leitura, mas exige recalcular os dias posteriores quando um evento atrasar.

**Trade-off:** pouco trabalho por lançamento e agregação exata; leitura cresce com os dias disponíveis para o lojista. Validar com dados representativos antes de decidir por snapshots.

## ADR-04 · Fronteiras corporativas no alvo e execução local mínima

**Decisão:** gateway REST, WAF e OAuth2/JWT para o cliente, mTLS no caminho interno e duas instâncias RDS Multi-AZ no alvo. ECS/Fargate permite atualização e capacidade independentes com os mesmos artefatos de aplicação. Docker Compose e tokens sintéticos permitem executar a entrega localmente.

**Alternativas:** centralizar todo o controle no gateway deixa o vínculo ao lojista e a identidade interna sob responsabilidade de um único ponto. Provisionar toda a infraestrutura para o desafio exigiria conta, gastos e credenciais para validar controles de infraestrutura.

**Trade-off:** autenticação corporativa, failover em zonas e deploy precisam de validação própria no ambiente-alvo. Os tokens do Compose exercitam apenas as regras de acesso da aplicação.
