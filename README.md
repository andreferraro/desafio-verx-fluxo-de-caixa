# Fluxo de caixa diário

Dois serviços: **Lançamentos**, para registrar e consultar créditos e débitos de um lojista, e **Consolidado**, para consultar o saldo diário. Um processo do domínio de Lançamentos repassa os registros confirmados ao Consolidado. O registro independe da disponibilidade do Consolidado.

## Rodar localmente

Use Docker com Compose v2 e um terminal Bash (Git Bash ou WSL no Windows). Execute na raiz:

```sh
docker compose up -d --build --wait
curl -fsS http://localhost:8081/readyz
curl -fsS http://localhost:8082/readyz
```

As portas escutam apenas na máquina local e usam credenciais de demonstração. Comece com uma base vazia.

```sh
TOKEN=demo-loja-token-2026
LAN=http://localhost:8081/v1/merchants/loja-demo
CON=http://localhost:8082/v1/merchants/loja-demo

curl -fsS -X POST "$LAN/entries" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: 9bea7d4f-50e9-4949-ad25-0c5e04d467c8' \
  -d '{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"10000"}'

curl -fsS -X POST "$LAN/entries" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: 52dc976e-0c87-4c2c-8ca3-b0fbfc7490ce' \
  -d '{"businessDate":"2026-12-01","direction":"DEBIT","amountMinor":"2500"}'

curl -fsS -H "Authorization: Bearer $TOKEN" "$LAN/entries?date=2026-12-01"
curl -fsS -H "Authorization: Bearer $TOKEN" "$CON/daily-balances/2026-12-01"
```

Após a projeção dos dois registros, a resposta do Consolidado tem `entryCount: "2"`, `creditsMinor: "10000"`, `debitsMinor: "2500"`, `openingBalanceMinor: "0"` e `closingBalanceMinor: "7500"` (R$ 75,00). Consulte novamente se a projeção estiver em andamento. Repetir um POST com a mesma chave e os mesmos dados devolve o lançamento original.

Use `docker compose down` para encerrar e preservar os dados. O comando `docker compose down -v` apaga os dados locais.

## Ler e verificar

- [Requisitos, domínios e contratos](docs/requisitos.md)
- [C4, arquitetura-alvo, segurança e operação](docs/arquitetura.md)
- [Decisões arquiteturais (ADRs)](docs/decisoes.md)
- [Como rodar os testes e evidências](docs/validacao.md)

O Compose executa os serviços em C# com ASP.NET Core e PostgreSQL. A AWS e os controles corporativos fazem parte do desenho de produção.
