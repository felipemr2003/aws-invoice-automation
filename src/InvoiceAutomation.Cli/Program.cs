using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using InvoiceAutomation.Application.Models;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Application.UseCases;
using InvoiceAutomation.Domain.Entities;
using InvoiceAutomation.Domain.Enums;
using InvoiceAutomation.Domain.Exceptions;
using InvoiceAutomation.Infrastructure;
using InvoiceAutomation.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;

namespace InvoiceAutomation.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool jsonMode = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        CliRuntime.CurrentCancellationToken = cts.Token;

        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("aws-invoice");
            config.ValidateExamples();

            config.AddCommand<BootstrapCommand>("bootstrap")
                .WithDescription("Provision S3 bucket, SQS queues (+DLQ), and DynamoDB tables idempotently.");

            config.AddBranch("batch", batch =>
            {
                batch.SetDescription("Manage invoice JSON batch uploads.");
                batch.AddCommand<UploadBatchCommand>("upload")
                    .WithDescription("Upload a JSON invoice batch file to S3 and enqueue it in SQS.");
                batch.AddCommand<PreSignBatchCommand>("presign")
                    .WithDescription("Generate a pre-signed S3 PUT URL for direct large-batch uploads.");
            });

            config.AddBranch("worker", worker =>
            {
                worker.SetDescription("Run the SQS/Lambda batch processor locally.");
                worker.AddCommand<RunWorkerCommand>("run")
                    .WithDescription("Drain and process pending messages from the SQS ingestion queue.");
            });

            config.AddBranch("invoices", inv =>
            {
                inv.SetDescription("Create and query processed invoices.");
                inv.AddCommand<CreateInvoiceCommand>("create")
                    .WithDescription("Create a single invoice synchronously with optional idempotency key.");
                inv.AddCommand<GetInvoiceCommand>("get")
                    .WithDescription("Fetch a single invoice by ID (O(1) lookup).");
                inv.AddCommand<ListInvoicesCommand>("list")
                    .WithDescription("List invoices using DynamoDB GSIs with cursor pagination.");
            });

            config.AddBranch("jobs", jobs =>
            {
                jobs.SetDescription("Inspect batch processing jobs.");
                jobs.AddCommand<ListJobsCommand>("list")
                    .WithDescription("List recent batch processing jobs chronologically with cursor pagination.");
                jobs.AddCommand<GetJobCommand>("get")
                    .WithDescription("Show full details and item errors for a batch job.");
            });

            config.AddBranch("dlq", dlq =>
            {
                dlq.SetDescription("Inspect and redrive Dead-Letter Queue messages.");
                dlq.AddCommand<InspectDlqCommand>("inspect")
                    .WithDescription("Peek messages currently sitting in the Dead-Letter Queue.");
                dlq.AddCommand<RedriveDlqCommand>("redrive")
                    .WithDescription("Move eligible transport-failed messages from the DLQ back to the ingestion queue.");
            });
        });

        try
        {
            return await app.RunAsync(args);
        }
        catch (OperationCanceledException)
        {
            CliHostFactory.WriteError(jsonMode, "Cancelled", "Operation was cancelled by the user.");
            return 130;
        }
        catch (DomainValidationException ex)
        {
            if (jsonMode)
            {
                CliHostFactory.PrintJson(new { error = "ValidationFailed", message = ex.Message, errors = ex.Errors });
            }
            else
            {
                Console.Error.WriteLine("Validation error:");
                foreach ((string field, string[] messages) in ex.Errors)
                {
                    foreach (string msg in messages)
                    {
                        Console.Error.WriteLine($"  {field}: {msg}");
                    }
                }
            }

            return 2;
        }
        catch (Exception ex) when (ex is DuplicateInvoiceException or IdempotencyConflictException)
        {
            CliHostFactory.WriteError(jsonMode, "Conflict", ex.Message);
            return 3;
        }
        catch (Exception ex)
        {
            CliHostFactory.WriteError(jsonMode, "Error", ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}

internal static class CliRuntime
{
    public static CancellationToken CurrentCancellationToken { get; set; } = CancellationToken.None;
}

public class AwsCommandSettings : CommandSettings
{
    [CommandOption("--endpoint <URL>")]
    [Description("AWS endpoint URL (e.g. http://localhost:4566 for local emulator/LocalStack).")]
    public string? Endpoint { get; init; }

    [CommandOption("--region <REGION>")]
    [Description("AWS region override (defaults to AWS_REGION / AwsPipeline__Region / us-east-1).")]
    public string? Region { get; init; }

    [CommandOption("--json")]
    [Description("Output results as structured JSON.")]
    public bool JsonOutput { get; init; }
}

internal static class CliHostFactory
{
    public static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static ServiceProvider BuildServiceProvider(AwsCommandSettings settings)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.Ordinal);

        string? region = settings.Region ?? Environment.GetEnvironmentVariable("AWS_REGION");
        if (!string.IsNullOrWhiteSpace(region))
        {
            overrides["AwsPipeline:Region"] = region;
        }

        string? endpoint = settings.Endpoint ?? Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            overrides["AwsPipeline:ServiceUrl"] = endpoint;
        }

        IConfiguration configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddInMemoryCollection(overrides)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(settings.JsonOutput ? LogLevel.None : LogLevel.Warning);
            builder.AddSimpleConsole();
        });
        services.AddAwsInfrastructure(configuration);
        services.AddSingleton<InvoiceBatchFunction>(sp => new InvoiceBatchFunction(sp));
        services.AddSingleton<LocalQueueWorkerRunner>();

        return services.BuildServiceProvider();
    }

    public static void PrintJson<T>(T value)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, PrettyJson));
    }

    public static void WriteError(bool jsonMode, string code, string message)
    {
        if (jsonMode)
        {
            PrintJson(new { error = code, message });
        }
        else
        {
            Console.Error.WriteLine($"{code}: {message}");
        }
    }
}

public sealed class BootstrapCommand : AsyncCommand<AwsCommandSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, AwsCommandSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        IAwsResourceBootstrapper bootstrapper = scope.ServiceProvider.GetRequiredService<IAwsResourceBootstrapper>();

        await bootstrapper.EnsureResourcesAsync(CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(new { status = "bootstrapped" });
        }
        else
        {
            AnsiConsole.MarkupLine("[green]AWS pipeline resources provisioned successfully.[/]");
        }

        return 0;
    }
}

public sealed class UploadBatchSettings : AwsCommandSettings
{
    [CommandArgument(0, "<FILE>")]
    [Description("Path to the JSON invoice batch file.")]
    public required string FilePath { get; init; }

    [CommandOption("--process")]
    [Description("Immediately invoke the local queue worker after uploading.")]
    public bool ProcessImmediately { get; init; }
}

public sealed class UploadBatchCommand : AsyncCommand<UploadBatchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, UploadBatchSettings settings)
    {
        if (!File.Exists(settings.FilePath))
        {
            CliHostFactory.WriteError(settings.JsonOutput, "FileNotFound", $"File not found: {settings.FilePath}");
            return 1;
        }

        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        PipelineSettings pipelineSettings = sp.GetRequiredService<PipelineSettings>();
        long fileSize = new FileInfo(settings.FilePath).Length;
        if (fileSize > pipelineSettings.MaxBatchFileSizeBytes)
        {
            throw new DomainValidationException(
                "file",
                $"Batch file size ({fileSize} bytes) exceeds maximum allowed limit of {pipelineSettings.MaxBatchFileSizeBytes} bytes.");
        }

        CancellationToken ct = CliRuntime.CurrentCancellationToken;
        string jsonContent = await File.ReadAllTextAsync(settings.FilePath, ct);
        string fileName = Path.GetFileName(settings.FilePath);

        using IServiceScope scope = sp.CreateScope();
        UploadBatchUseCase uploadUseCase = scope.ServiceProvider.GetRequiredService<UploadBatchUseCase>();

        BatchUploadResult uploadResult = await uploadUseCase.ExecuteAsync(fileName, jsonContent, cancellationToken: ct);

        WorkerPollSummary? workerSummary = null;
        BatchJobDto? jobAfterProcess = null;
        if (settings.ProcessImmediately)
        {
            LocalQueueWorkerRunner runner = sp.GetRequiredService<LocalQueueWorkerRunner>();
            workerSummary = await runner.DrainOnceAsync(ct);
            QueryBatchJobsUseCase jobQuery = scope.ServiceProvider.GetRequiredService<QueryBatchJobsUseCase>();
            jobAfterProcess = await jobQuery.GetByIdAsync(uploadResult.JobId, ct);
        }

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(new { upload = uploadResult, worker = workerSummary, job = jobAfterProcess });
        }
        else
        {
            AnsiConsole.MarkupLine($"[green]Uploaded batch:[/] JobId=[bold]{uploadResult.JobId}[/], Key={Markup.Escape(uploadResult.ObjectKey)}");
            if (jobAfterProcess is not null)
            {
                AnsiConsole.MarkupLine(
                    $"Processed -> Status=[bold]{jobAfterProcess.Status}[/], Total={jobAfterProcess.TotalItems}, Succeeded=[green]{jobAfterProcess.SucceededCount}[/], Duplicates=[yellow]{jobAfterProcess.DuplicateCount}[/], Failed=[red]{jobAfterProcess.FailedCount}[/]");
            }
        }

        if (workerSummary is { Failed: > 0 } || string.Equals(jobAfterProcess?.Status, nameof(BatchJobStatus.Failed), StringComparison.Ordinal))
        {
            return 5;
        }

        return 0;
    }
}

public sealed class PreSignBatchSettings : AwsCommandSettings
{
    [CommandArgument(0, "<FILENAME>")]
    [Description("Target JSON filename for the S3 pre-signed PUT URL.")]
    public required string FileName { get; init; }
}

public sealed class PreSignBatchCommand : AsyncCommand<PreSignBatchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, PreSignBatchSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        RequestBatchUploadUrlUseCase useCase = scope.ServiceProvider.GetRequiredService<RequestBatchUploadUrlUseCase>();

        PreSignedUploadResult result = await useCase.ExecuteAsync(
            settings.FileName,
            cancellationToken: CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(result);
        }
        else
        {
            AnsiConsole.MarkupLine($"[green]Pre-signed upload URL ready[/] (JobId=[bold]{result.JobId}[/], expires {result.ExpiresAtUtc:O})");
            AnsiConsole.WriteLine(result.UploadUrl);
        }

        return 0;
    }
}

public sealed class RunWorkerCommand : AsyncCommand<AwsCommandSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, AwsCommandSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        LocalQueueWorkerRunner runner = sp.GetRequiredService<LocalQueueWorkerRunner>();

        WorkerPollSummary summary = await runner.DrainOnceAsync(CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(summary);
        }
        else
        {
            AnsiConsole.MarkupLine(
                $"[green]Worker finished:[/] Received={summary.Received}, Succeeded=[green]{summary.Succeeded}[/], Failed=[red]{summary.Failed}[/]");
        }

        return summary.Failed > 0 ? 1 : 0;
    }
}

public sealed class CreateInvoiceSettings : AwsCommandSettings
{
    [CommandOption("--id <INVOICE_ID>")]
    public required string InvoiceId { get; init; }

    [CommandOption("--customer-id <CUSTOMER_ID>")]
    public required string CustomerId { get; init; }

    [CommandOption("--customer-name <CUSTOMER_NAME>")]
    public required string CustomerName { get; init; }

    [CommandOption("--amount <AMOUNT>")]
    public decimal Amount { get; init; }

    [CommandOption("--currency <CURRENCY>")]
    [DefaultValue("BRL")]
    public string Currency { get; init; } = "BRL";

    [CommandOption("--issued-at <YYYY-MM-DD>")]
    public required string IssuedAt { get; init; }

    [CommandOption("--tax-id <TAX_ID>")]
    public string? TaxId { get; init; }

    [CommandOption("--idempotency-key <KEY>")]
    public string? IdempotencyKey { get; init; }
}

public sealed class CreateInvoiceCommand : AsyncCommand<CreateInvoiceSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, CreateInvoiceSettings settings)
    {
        if (!DateOnly.TryParseExact(settings.IssuedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly issuedAt))
        {
            throw new DomainValidationException("issuedAt", "Date must be in yyyy-MM-dd format.");
        }

        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        CreateInvoiceUseCase useCase = scope.ServiceProvider.GetRequiredService<CreateInvoiceUseCase>();

        CreateInvoiceResult result = await useCase.ExecuteAsync(
            new CreateInvoiceRequest(
                settings.InvoiceId,
                settings.CustomerId,
                settings.CustomerName,
                settings.Amount,
                settings.Currency,
                issuedAt,
                settings.TaxId),
            settings.IdempotencyKey,
            CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(result);
        }
        else
        {
            string tag = result.IsIdempotentReplay ? "[yellow](idempotent replay)[/]" : "[green](created)[/]";
            AnsiConsole.MarkupLine(
                $"Invoice [bold]{Markup.Escape(result.Invoice.InvoiceId)}[/] {tag} — {result.Invoice.Amount:F2} {result.Invoice.Currency}");
        }

        return 0;
    }
}

public sealed class GetInvoiceSettings : AwsCommandSettings
{
    [CommandArgument(0, "<INVOICE_ID>")]
    public required string InvoiceId { get; init; }
}

public sealed class GetInvoiceCommand : AsyncCommand<GetInvoiceSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, GetInvoiceSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        QueryInvoicesUseCase useCase = scope.ServiceProvider.GetRequiredService<QueryInvoicesUseCase>();

        InvoiceDto? invoice = await useCase.GetByIdAsync(settings.InvoiceId, CliRuntime.CurrentCancellationToken);
        if (invoice is null)
        {
            CliHostFactory.WriteError(settings.JsonOutput, "NotFound", $"Invoice '{settings.InvoiceId}' not found.");
            return 4;
        }

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(invoice);
        }
        else
        {
            var table = new Table().AddColumns("Field", "Value");
            table.AddRow("InvoiceId", Markup.Escape(invoice.InvoiceId));
            table.AddRow("Customer", $"{Markup.Escape(invoice.CustomerName)} ({Markup.Escape(invoice.CustomerId)})");
            table.AddRow("Amount", $"{invoice.Amount:F2} {invoice.Currency}");
            table.AddRow("IssuedAt", invoice.IssuedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            table.AddRow("Status", invoice.Status);
            table.AddRow("BatchJobId", Markup.Escape(invoice.BatchJobId ?? "-"));
            table.AddRow("SourceFile", Markup.Escape(invoice.SourceFile ?? "-"));
            AnsiConsole.Write(table);
        }

        return 0;
    }
}

public sealed class ListInvoicesSettings : AwsCommandSettings
{
    [CommandOption("--customer <CUSTOMER_ID>")]
    public string? CustomerId { get; init; }

    [CommandOption("--status <STATUS>")]
    public string? Status { get; init; }

    [CommandOption("--limit <LIMIT>")]
    [DefaultValue(50)]
    public int Limit { get; init; } = 50;

    [CommandOption("--next-token <TOKEN>")]
    public string? NextToken { get; init; }
}

public sealed class ListInvoicesCommand : AsyncCommand<ListInvoicesSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ListInvoicesSettings settings)
    {
        InvoiceStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(settings.Status))
        {
            if (!Enum.TryParse<InvoiceStatus>(settings.Status, ignoreCase: true, out InvoiceStatus st))
            {
                throw new DomainValidationException("status", $"Invalid status '{settings.Status}'.");
            }

            parsedStatus = st;
        }

        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        QueryInvoicesUseCase useCase = scope.ServiceProvider.GetRequiredService<QueryInvoicesUseCase>();

        PagedResult<InvoiceDto> page = await useCase.QueryAsync(
            new InvoiceQueryFilter(settings.CustomerId, parsedStatus, settings.Limit, settings.NextToken),
            CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(page);
        }
        else
        {
            var table = new Table().AddColumns("Invoice ID", "Customer ID", "Customer Name", "Amount", "Issued At", "Status");
            foreach (InvoiceDto inv in page.Items)
            {
                table.AddRow(
                    Markup.Escape(inv.InvoiceId),
                    Markup.Escape(inv.CustomerId),
                    Markup.Escape(inv.CustomerName),
                    $"{inv.Amount:F2} {inv.Currency}",
                    inv.IssuedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    inv.Status);
            }

            AnsiConsole.Write(table);
            AnsiConsole.MarkupLine($"[grey]Total returned: {page.Items.Count}[/]");
            if (!string.IsNullOrWhiteSpace(page.NextToken))
            {
                AnsiConsole.MarkupLine($"[grey]NextToken: {Markup.Escape(page.NextToken)}[/]");
            }
        }

        return 0;
    }
}

public sealed class ListJobsSettings : AwsCommandSettings
{
    [CommandOption("--limit <LIMIT>")]
    [DefaultValue(20)]
    public int Limit { get; init; } = 20;

    [CommandOption("--next-token <TOKEN>")]
    public string? NextToken { get; init; }
}

public sealed class ListJobsCommand : AsyncCommand<ListJobsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ListJobsSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        QueryBatchJobsUseCase useCase = scope.ServiceProvider.GetRequiredService<QueryBatchJobsUseCase>();

        PagedResult<BatchJobDto> page = await useCase.ListRecentAsync(
            settings.Limit,
            settings.NextToken,
            CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(page);
        }
        else
        {
            var table = new Table().AddColumns("Job ID", "Status", "Total", "OK", "Dup", "Failed", "S3 Key");
            foreach (BatchJobDto job in page.Items)
            {
                table.AddRow(
                    Markup.Escape(job.JobId),
                    job.Status,
                    job.TotalItems.ToString(CultureInfo.InvariantCulture),
                    job.SucceededCount.ToString(CultureInfo.InvariantCulture),
                    job.DuplicateCount.ToString(CultureInfo.InvariantCulture),
                    job.FailedCount.ToString(CultureInfo.InvariantCulture),
                    Markup.Escape(job.ObjectKey));
            }

            AnsiConsole.Write(table);
            if (!string.IsNullOrWhiteSpace(page.NextToken))
            {
                AnsiConsole.MarkupLine($"[grey]NextToken: {Markup.Escape(page.NextToken)}[/]");
            }
        }

        return 0;
    }
}

public sealed class GetJobSettings : AwsCommandSettings
{
    [CommandArgument(0, "<JOB_ID>")]
    public required string JobId { get; init; }
}

public sealed class GetJobCommand : AsyncCommand<GetJobSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, GetJobSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        QueryBatchJobsUseCase useCase = scope.ServiceProvider.GetRequiredService<QueryBatchJobsUseCase>();

        BatchJobDto? job = await useCase.GetByIdAsync(settings.JobId, CliRuntime.CurrentCancellationToken);
        if (job is null)
        {
            CliHostFactory.WriteError(settings.JsonOutput, "NotFound", $"Job '{settings.JobId}' not found.");
            return 4;
        }

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(job);
        }
        else
        {
            AnsiConsole.MarkupLine($"[bold]{job.JobId}[/] — Status: {job.Status}, Total: {job.TotalItems}, Succeeded: {job.SucceededCount}, Duplicates: {job.DuplicateCount}, Failed: {job.FailedCount}");
            if (job.Errors.Count > 0)
            {
                var errTable = new Table().AddColumns("Index", "InvoiceId", "Code", "Message");
                foreach (BatchItemError err in job.Errors)
                {
                    errTable.AddRow(
                        err.ItemIndex.ToString(CultureInfo.InvariantCulture),
                        Markup.Escape(err.InvoiceId ?? "-"),
                        Markup.Escape(err.ErrorCode),
                        Markup.Escape(err.Message));
                }

                AnsiConsole.Write(errTable);
                if (job.ErrorsTruncated)
                {
                    AnsiConsole.MarkupLine("[yellow]Note: Error list was truncated at 100 items.[/]");
                }
            }
        }

        return 0;
    }
}

public sealed class DlqLimitSettings : AwsCommandSettings
{
    [CommandOption("--limit <LIMIT>")]
    [DefaultValue(10)]
    public int Limit { get; init; } = 10;
}

public sealed class InspectDlqCommand : AsyncCommand<DlqLimitSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DlqLimitSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        DeadLetterQueueUseCase useCase = scope.ServiceProvider.GetRequiredService<DeadLetterQueueUseCase>();

        IReadOnlyList<DeadLetterMessage> messages = await useCase.InspectAsync(settings.Limit, CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(messages.Select(DeadLetterSummaryDto.FromEntity).ToArray());
        }
        else
        {
            var table = new Table().AddColumns("Message ID", "Receives", "Body Preview");
            foreach (DeadLetterMessage msg in messages)
            {
                string preview = msg.Body.Length > 100 ? msg.Body[..100] + "..." : msg.Body;
                table.AddRow(
                    Markup.Escape(msg.MessageId),
                    msg.ApproximateReceiveCount.ToString(CultureInfo.InvariantCulture),
                    Markup.Escape(preview));
            }

            AnsiConsole.Write(table);
            AnsiConsole.MarkupLine($"[grey]Total messages inspected: {messages.Count}[/]");
        }

        return 0;
    }
}

public sealed class RedriveDlqCommand : AsyncCommand<DlqLimitSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, DlqLimitSettings settings)
    {
        await using ServiceProvider sp = CliHostFactory.BuildServiceProvider(settings);
        using IServiceScope scope = sp.CreateScope();
        DeadLetterQueueUseCase useCase = scope.ServiceProvider.GetRequiredService<DeadLetterQueueUseCase>();

        DlqRedriveResult result = await useCase.RedriveAsync(settings.Limit, CliRuntime.CurrentCancellationToken);

        if (settings.JsonOutput)
        {
            CliHostFactory.PrintJson(result);
        }
        else
        {
            AnsiConsole.MarkupLine(
                $"[green]DLQ redrive completed:[/] Redriven=[green]{result.RedrivenCount}[/], Skipped=[yellow]{result.SkippedCount}[/]");
        }

        return 0;
    }
}
