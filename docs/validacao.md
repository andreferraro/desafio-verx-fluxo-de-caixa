# Validação

## Executar

Use o SDK .NET 10 e Docker Compose v2. Os comandos abaixo usam Bash.

```sh
dotnet run --project test/FluxoCaixa.Tests -- unit
```

Para a carga, use um projeto Compose novo, com as portas 8081 e 8082 livres. Rode a carga primeiro e o aceite HTTP em seguida:

```sh
docker compose -p fluxo-caixa-validacao up -d --build --wait
dotnet run --project test/FluxoCaixa.HttpChecks -- load
dotnet run --project test/FluxoCaixa.HttpChecks -- acceptance
docker compose -p fluxo-caixa-validacao down -v
```

A carga prepara 180 dias com um crédito e um débito por dia. Durante 20 s, envia 50 consultas/s e 5 créditos/s numa data própria. As respostas dos dias anteriores devem coincidir com os valores da massa. No dia com escrita, saldo e contagem devem corresponder a um estado válido da projeção, que precisa avançar durante o teste e convergir para o valor exato. Use `LOAD_SECONDS` para escolher de 5 a 120 s. Atraso de envio acima de 20 ms no p95 torna o ensaio inconclusivo.

A integração usa dois bancos descartáveis. As portas dos bancos ficam em loopback e os testes limpam tabelas em bancos cujo nome termina em `_test`.

```sh
docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao up -d --wait ledger-db consolidator-db
docker compose -p fluxo-caixa-integracao exec -T ledger-db \
  psql -v ON_ERROR_STOP=1 -U ledger -d postgres -c 'CREATE DATABASE ledger_test'
docker compose -p fluxo-caixa-integracao exec -T consolidator-db \
  psql -v ON_ERROR_STOP=1 -U consolidation -d postgres -c 'CREATE DATABASE consolidation_test'

LEDGER_TEST_DB='Host=127.0.0.1;Port=15481;Database=ledger_test;Username=ledger;Password=ledger_local_only' \
CONSOLIDATOR_TEST_DB='Host=127.0.0.1;Port=15482;Database=consolidation_test;Username=consolidation;Password=consolidation_local_only' \
dotnet run --project test/FluxoCaixa.Tests -- integration

docker compose -f compose.yaml -f test/compose.integration.yaml -p fluxo-caixa-integracao down -v
```

## O que os testes cobrem

| Requisito | Evidência |
|---|---|
| RF-01 | Validação de valor e data, atomicidade do registro e da outbox, idempotência concorrente e conflito de chave. |
| RF-02 | Consulta por data, paginação e isolamento por lojista. |
| RF-03 | Valores exatos, saldo em dia sem movimento, retroatividade e deduplicação concorrente. |
| RNF-01 | Encerramento do processo HTTP do Consolidado durante novos registros, retorno com o saldo correto e reenvio após perda de resposta. A simulação de restauração repõe uma projeção antiga e confere o efeito do reenvio por ID e por saldo. |
| RNF-02 | 1.000 consultas em 20 s, 0% de perda e p95 de 5,30 ms no ensaio local. As 100 escritas foram aceitas; a projeção avançou durante a carga e convergiu para R$ 1.375,00. |
| RNF-03 | Autenticação e isolamento locais, incluindo a credencial interna. JWT e mTLS corporativos exigem validação no alvo. |
| RNF-04 | Prontidão, métricas, reservas concorrentes e retomada de reserva expirada. |

**Ambiente verificado:** SDK .NET 10.0.405 e PostgreSQL 17.12 nativo. Passaram 3 testes unitários, 7 de integração e o aceite HTTP. O exemplo do README retornou R$ 75,00. A configuração do Compose passou na validação. A inicialização em contêineres e os testes na AWS ficam para os respectivos ambientes.
