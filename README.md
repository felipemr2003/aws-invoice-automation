# AWS Invoice Automation (.NET 10)

Pipeline backend serverless e orientado a eventos na AWS para **ingestão, validação, processamento assíncrono em lote, idempotência transacional, paginação por cursor, segurança por API Key, Infraestrutura como Código (Terraform) e operação via CLI/API de Notas Fiscais (Invoices)**, construído em **.NET 10 (LTS)** com Clean Architecture.

---

## Arquitetura da Solução

```mermaid
flowchart LR
    subgraph Entry["Pontos de Entrada"]
        CLI["CLI .NET (aws-invoice)"]
        HTTP["API Gateway HTTP API + Minimal API (.NET 10 Lambda)"]
    end

    subgraph Security["Autenticação & Isolamento"]
        AUTH["API Key Auth (FixedTimeEquals) • OperatorOnly / AdminOnly"]
    end

    subgraph Async["Pipeline Assíncrono em Lote"]
        S3["S3 Bucket (raw-invoices • SSE + TLS + Versioning)"]
        SQS["SQS Ingestion Queue"]
        DLQ["SQS Dead-Letter Queue (14d + CloudWatch Alarm)"]
        Worker["Lambda Worker (.NET 10 arm64 • ReportBatchItemFailures)"]
    end

    subgraph Storage["Persistência DynamoDB (Zero Scan)"]
        TInv["Invoices + GSIs (customer / status / recent-created)"]
        TJobs["BatchJobs + GSI (recent-created) + TTL"]
        TIdem["Idempotency + TTL (TransactWriteItems)"]
    end

    CLI --> S3
    CLI --> SQS
    CLI --> TInv
    CLI --> DLQ
    HTTP --> AUTH
    AUTH --> TInv
    AUTH --> TIdem
    AUTH -->|"Direct ou Pre-Signed PUT"| S3
    AUTH -->|"AdminOnly"| DLQ
    S3 -->|"s3:ObjectCreated:incoming/*.json"| SQS
    SQS --> Worker
    Worker -->|"Concorrência limitada + idempotência"| TInv
    Worker -->|"Resumo e erros do lote"| TJobs
    Worker -->|"Itens inválidos / falhas"| DLQ
```

### Principais Decisões de Engenharia

- **.NET 10 (LTS) + Clean Architecture (`Domain` → `Application` → `Infrastructure` → `Worker` / `Api` / `Cli`)**: domínio e casos de uso 100% desacoplados do AWS SDK.
- **Segurança *Fail-Closed* por API Key**:
  - Comparação em tempo constante (`CryptographicOperations.FixedTimeEquals` sobre SHA-256) com separação de papéis: `OperatorOnly` (`/api/v1/invoices*`, `/api/v1/batches*`, `/api/v1/jobs*`) e `AdminOnly` (`/api/v1/dlq*`).
  - `GET /health` anônimo; `/api/v1/admin/bootstrap` existe apenas em `Development` (produção usa Terraform).
- **Idempotência Transacional + TTL**:
  - `TransactWriteItems` atômico em `Invoices` + `Idempotency` com `Idempotency-Key` e hash SHA-256 canônico (evita *race conditions* e falhas parciais).
- **Zero `ScanAsync` + Paginação por Cursor (`nextToken`)**:
  - GSIs cronológicos (`recent-created-index`) em `Invoices` e `BatchJobs` com cursores opacos Base64Url validados (`DynamoDbCursorCodec`), além de `customer-issued-index` e `status-issued-index`.
- **Upload Direto e S3 Pre-Signed URL**:
  - Suporta tanto upload direto (com limite de streaming `413 Payload Too Large`) quanto `POST /api/v1/batches/upload-url` / `aws-invoice batch presign` para lotes grandes diretamente no S3 (contornando o limite síncrono de 6 MB da AWS Lambda).
- **Resiliência e Processamento Concorrente no Worker**:
  - Lambda Handler real de 2 parâmetros (`FunctionHandlerAsync(SQSEvent, ILambdaContext)`) com cancelamento por deadline (`context.RemainingTime`), `ReportBatchItemFailures`, `Parallel.ForEachAsync` com concorrência limitada, proteção contra amplificação no redrive da DLQ e `s3:TestEvent`.
- **Infraestrutura como Código (Terraform) + Docker/LocalStack**:
  - Módulos Terraform em [infra/terraform](infra/terraform) (`storage`, `messaging`, `database`, `compute`) com IAM *least-privilege*, S3 TLS+SSE+versionamento, SQS+DLQ 14 dias, Lambdas `arm64`, API Gateway HTTP API e alarme CloudWatch de DLQ.
  - Containers multi-stage *non-root* ([docker/Dockerfile.api](docker/Dockerfile.api), [docker/Dockerfile.worker](docker/Dockerfile.worker)) e [docker-compose.yml](docker-compose.yml) com LocalStack.

---

## Estrutura do Projeto

```text
aws-invoice-automation/
├── src/
│   ├── InvoiceAutomation.Domain/          # Entidades, invariantes e exceções tipadas
│   ├── InvoiceAutomation.Application/     # Ports, DTOs paginados e casos de uso
│   ├── InvoiceAutomation.Infrastructure/  # Adapters AWS SDK (S3, SQS, DynamoDB, CursorCodec)
│   ├── InvoiceAutomation.Worker/          # Lambda Handler SQS/S3 (2-arg) + runner local
│   ├── InvoiceAutomation.Api/             # Minimal API (.NET 10 Lambda) + Auth API Key
│   └── InvoiceAutomation.Cli/             # CLI operacional com Spectre.Console (aws-invoice)
├── tests/
│   ├── InvoiceAutomation.UnitTests/       # Testes unitários (Domain, UseCases, Codec, Worker)
│   └── InvoiceAutomation.IntegrationTests/# Testes E2E (Auth, Paginação, Pre-Signed S3, DLQ)
├── infra/terraform/                       # IaC modular AWS (storage, messaging, database, compute)
├── docker/                                # Dockerfiles multi-stage non-root (API & Worker)
├── docker-compose.yml                     # Ambiente LocalStack + API via Docker
├── samples/                               # Lotes JSON de exemplo (válidos e mistos)
├── scripts/                               # Emulador AWS local sem Docker (moto_server)
└── .github/workflows/ci.yml               # CI: .NET 10 + LocalStack + Terraform + Docker
```

---

## Como Executar Localmente (Sem Docker)

### 1. Subir o emulador AWS local (S3, SQS, DynamoDB)

```powershell
.\scripts\start-aws-emulator.ps1
```

### 2. Provisionar recursos AWS e operar via CLI

```powershell
# Provisionar S3, SQS + DLQ e DynamoDB (+ GSIs + TTL)
dotnet run --project src/InvoiceAutomation.Cli -- bootstrap --endpoint http://127.0.0.1:4566

# Enviar lote misto, enfileirar no SQS e processar com o Worker
dotnet run --project src/InvoiceAutomation.Cli -- batch upload samples/mixed-invoices.json --process --endpoint http://127.0.0.1:4566

# Gerar URL pré-assinada do S3 para upload direto de lotes grandes
dotnet run --project src/InvoiceAutomation.Cli -- batch presign large-batch.json --endpoint http://127.0.0.1:4566

# Listar notas paginadas por cursor (sem Scan) ou filtradas por cliente (GSI)
dotnet run --project src/InvoiceAutomation.Cli -- invoices list --limit 10 --endpoint http://127.0.0.1:4566
dotnet run --project src/InvoiceAutomation.Cli -- invoices list --customer CUST-GAMMA --endpoint http://127.0.0.1:4566

# Consultar jobs e inspecionar/redrivar a DLQ
dotnet run --project src/InvoiceAutomation.Cli -- jobs list --limit 10 --endpoint http://127.0.0.1:4566
dotnet run --project src/InvoiceAutomation.Cli -- dlq inspect --endpoint http://127.0.0.1:4566
```

### 3. Executar com Docker Compose (opcional)

```powershell
docker compose up --build
```

A API fica disponível em `http://localhost:8080` exigindo `X-Api-Key: local-dev-operator-key` (ou `local-dev-admin-key` para `/api/v1/dlq*`).

---

## Provisionamento na AWS (Terraform)

```bash
cd infra/terraform
terraform init
terraform plan -var="api_key=$OPERATOR_KEY" -var="admin_api_key=$ADMIN_KEY"
terraform apply -var="api_key=$OPERATOR_KEY" -var="admin_api_key=$ADMIN_KEY"
```

---

## Testes Automatizados

```powershell
dotnet build AwsInvoiceAutomation.sln --configuration Release
dotnet test AwsInvoiceAutomation.sln --configuration Release --verbosity normal
```

---

## Roadmap

- [x] **V1 — Core Serverless & CLI (.NET 10):** Clean Architecture, validação de domínio, idempotência transacional, S3 → SQS → Lambda Worker → DynamoDB com GSIs, BatchJobs, DLQ + redrive seguro, CLI Spectre.Console, Minimal API, testes unitários/E2E e CI LocalStack.
- [x] **V2 — Produção, Segurança & IaC:** Autenticação API Key (`OperatorOnly` / `AdminOnly`), eliminação total de `ScanAsync` com GSIs cronológicos + paginação por cursor (`nextToken`), S3 Pre-Signed Upload URL, processamento concorrente limitado no Worker, Terraform modular completo (`storage`, `messaging`, `database`, `compute`), Dockerfiles multi-stage *non-root* + `docker-compose.yml` e validação Terraform/Docker no CI.
- [ ] **V3 — Observabilidade Avançada & Deploy Real:** Métricas CloudWatch EMF, relatórios de auditoria/exportação na CLI, testes de carga e pipeline CD de empacotamento/deploy das Lambdas `arm64`.

---

## Licença

Este projeto está licenciado sob a licença **MIT** — consulte [LICENSE](LICENSE).
