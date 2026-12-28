# AWS Invoice Automation (.NET 10)

Pipeline backend serverless e orientado a eventos na AWS para **ingestão, validação, processamento assíncrono em lote, idempotência e operação via CLI/API de Notas Fiscais (Invoices)**, construído em **.NET 10 (LTS)** com Clean Architecture.

---

## Arquitetura da Solução

```mermaid
flowchart LR
    subgraph Entry["Pontos de Entrada"]
        CLI["CLI .NET (aws-invoice)"]
        HTTP["Minimal API / API Gateway HTTP API"]
    end

    subgraph Async["Pipeline Assíncrono em Lote"]
        S3["S3 Bucket (raw-invoices)"]
        SQS["SQS Ingestion Queue"]
        DLQ["SQS Dead-Letter Queue"]
        Worker["Lambda Worker (SQSBatchResponse / ReportBatchItemFailures)"]
    end

    subgraph Storage["Persistência DynamoDB"]
        TInv["Tabela Invoices + GSIs (customer / status)"]
        TJobs["Tabela BatchJobs (auditoria de lotes)"]
        TIdem["Tabela Idempotency (TTL)"]
    end

    CLI --> S3
    CLI --> SQS
    CLI --> TInv
    CLI --> DLQ
    HTTP --> TInv
    HTTP --> TIdem
    HTTP --> S3
    HTTP --> SQS
    HTTP --> DLQ
    S3 -->|"s3:ObjectCreated:.json / BatchMessage"| SQS
    SQS --> Worker
    Worker -->|"Itens válidos (idempotentes)"| TInv
    Worker -->|"Resumo e erros do lote"| TJobs
    Worker -->|"Itens inválidos / falhas"| DLQ
```

### Principais Decisões de Engenharia

- **.NET 10 (LTS) + Clean Architecture (`Domain` → `Application` → `Infrastructure` → `Worker` / `Api` / `Cli`)**: regras de negócio e validação estrita totalmente desacopladas do AWS SDK.
- **Idempotência de Ponta a Ponta**:
  - Na ingestão síncrona (`POST /api/v1/invoices` e `invoices create`): suporte ao header/opção `Idempotency-Key` com hash SHA-256 do payload canônico (retorna *replay* se o payload for idêntico e `409 Conflict` se o payload divergir).
  - Na persistência DynamoDB: `PutItem` atômico com `ConditionExpression = "attribute_not_exists(invoice_id)"`, evitando sobrescritas silenciosas em reprocessamentos.
- **Resiliência e Falhas Parciais no Pipeline Assíncrono**:
  - Handler Lambda real (`InvoiceBatchFunction`) com suporte a **`ReportBatchItemFailures`**, múltiplos registros por evento S3 e `UrlDecode` correto da chave do objeto.
  - Um registro corrompido dentro de um lote JSON **não derruba o lote inteiro**: os itens válidos são persistidos, duplicatas são contabilizadas, os erros ficam rastreados no `BatchJob` e o registro inválido é enviado à **Dead-Letter Queue (DLQ)** para inspeção e *redrive*.
- **Consultas Eficientes em DynamoDB (GSIs)**:
  - Busca O(1) por `invoice_id` e consultas por `customer_id` (`customer-issued-index`) e `status` (`status-issued-index`), evitando `Scan` desnecessário em consultas filtradas.
- **Execução Local 100% Sem Docker (e Compatível com LocalStack/AWS)**:
  - Usa o protocolo real do AWS SDK (`AWS_ENDPOINT_URL=http://localhost:4566`), funcionando localmente com `moto_server` (sem exigir Docker Desktop) e no CI do GitHub Actions contra **LocalStack** real.

---

## Estrutura do Projeto

```text
aws-invoice-automation/
├── src/
│   ├── InvoiceAutomation.Domain/          # Entidades, validações de domínio e exceções tipadas
│   ├── InvoiceAutomation.Application/     # Ports (interfaces), DTOs e casos de uso
│   ├── InvoiceAutomation.Infrastructure/  # Adapters AWS SDK (S3, SQS, DynamoDB) e Bootstrap
│   ├── InvoiceAutomation.Worker/          # Lambda Handler SQS/S3 + runner local de fila
│   ├── InvoiceAutomation.Api/             # ASP.NET Core Minimal API (pronta para AWS Lambda HTTP API)
│   └── InvoiceAutomation.Cli/             # CLI operacional com Spectre.Console (aws-invoice)
├── tests/
│   ├── InvoiceAutomation.UnitTests/       # Testes unitários (Domain, UseCases, Lambda Handler)
│   └── InvoiceAutomation.IntegrationTests/# Testes E2E contra S3, SQS, DLQ e DynamoDB emulados
├── samples/                               # Lotes JSON de exemplo (válidos e mistos com erro/duplicata)
├── scripts/                               # Script PowerShell para subir emulador AWS local (moto_server)
└── .github/workflows/ci.yml               # Pipeline CI com build, unit tests e LocalStack E2E
```

---

## Como Executar Localmente (Sem Docker)

### Pré-requisitos
- **.NET 10 SDK** (ou superior com runtime .NET 10)
- **Python 3.12+** (apenas para rodar o emulador local `moto_server`, instalado em `.venv/` dentro do próprio repositório)

### 1. Subir o emulador AWS local (S3, SQS, DynamoDB)

```powershell
.\scripts\start-aws-emulator.ps1
```

Isso sobe o emulador AWS em `http://127.0.0.1:4566`.

### 2. Provisionar recursos AWS (Bucket S3, Filas SQS + DLQ e Tabelas DynamoDB + GSIs)

```powershell
dotnet run --project src/InvoiceAutomation.Cli -- bootstrap --endpoint http://127.0.0.1:4566
```

### 3. Operar o pipeline via CLI

```powershell
# Enviar lote misto (válidas + duplicata + inválidas) para o S3, enfileirar no SQS e processar
dotnet run --project src/InvoiceAutomation.Cli -- batch upload samples/mixed-invoices.json --process --endpoint http://127.0.0.1:4566

# Listar notas processadas filtrando por cliente (via DynamoDB GSI)
dotnet run --project src/InvoiceAutomation.Cli -- invoices list --customer CUST-GAMMA --endpoint http://127.0.0.1:4566

# Criar nota síncrona com Idempotency-Key
dotnet run --project src/InvoiceAutomation.Cli -- invoices create `
  --id INV-CLI-001 --customer-id CUST-ACME --customer-name "Acme Ltda" `
  --amount 599.90 --currency BRL --issued-at 2026-12-22 `
  --idempotency-key req-001 --endpoint http://127.0.0.1:4566

# Consultar histórico de lotes (BatchJobs) e inspecionar erros na DLQ
dotnet run --project src/InvoiceAutomation.Cli -- jobs list --endpoint http://127.0.0.1:4566
dotnet run --project src/InvoiceAutomation.Cli -- dlq inspect --endpoint http://127.0.0.1:4566
```

> Todos os comandos da CLI aceitam `--json` para integração com scripts e pipelines CI/CD.

### 4. Subir a Minimal API (opcional)

```powershell
dotnet run --project src/InvoiceAutomation.Api
```

Endpoints principais:
- `GET /health`
- `POST /api/v1/invoices` (aceita header `Idempotency-Key` e `X-Correlation-Id`)
- `GET /api/v1/invoices/{invoiceId}`
- `GET /api/v1/invoices?customerId=...&status=...`
- `POST /api/v1/batches/upload?fileName=...`
- `GET /api/v1/jobs` e `GET /api/v1/jobs/{jobId}`
- `GET /api/v1/dlq` e `POST /api/v1/dlq/redrive`

---

## Testes Automatizados

Os testes de integração sobem automaticamente uma instância isolada do `moto_server` (ou usam `AWS_ENDPOINT_URL` quando apontado para LocalStack):

```powershell
dotnet build AwsInvoiceAutomation.sln
dotnet test AwsInvoiceAutomation.sln --verbosity normal
```

---

## Roadmap

- [x] **V1 — Core Serverless & CLI (.NET 10):** Clean Architecture, validação de domínio, idempotência, S3 → SQS → Lambda Worker → DynamoDB com GSIs, tracking de BatchJobs, DLQ + redrive, CLI Spectre.Console, Minimal API, testes unitários e E2E, CI no GitHub Actions.
- [ ] **V2 — Produção & IaC:** Módulos **Terraform** (IAM *least-privilege*, S3 SSE + versionamento, SQS + DLQ, DynamoDB, Lambdas, API Gateway HTTP API, CloudWatch Alarms), autenticação por API Key na API, `Dockerfile` multi-stage *non-root* + `docker-compose.yml` com LocalStack, validação Terraform no CI.
- [ ] **V3 — Polimento & Operação Avançada:** Métricas estruturadas/EMF, relatórios de auditoria na CLI, testes de carga/falha transitória e guia de deploy real na AWS.

---

## Licença

Este projeto está licenciado sob a licença **MIT** — consulte [LICENSE](LICENSE).
