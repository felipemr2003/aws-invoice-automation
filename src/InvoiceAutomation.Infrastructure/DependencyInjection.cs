using Amazon;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.SQS;
using InvoiceAutomation.Application;
using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.Ports;
using InvoiceAutomation.Infrastructure.Bootstrap;
using InvoiceAutomation.Infrastructure.Messaging;
using InvoiceAutomation.Infrastructure.Options;
using InvoiceAutomation.Infrastructure.Persistence;
using InvoiceAutomation.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InvoiceAutomation.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAwsInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddOptions<AwsPipelineOptions>()
            .Bind(configuration.GetSection(AwsPipelineOptions.SectionName))
            .PostConfigure(opts =>
            {
                if (string.IsNullOrWhiteSpace(opts.ServiceUrl))
                {
                    string? envEndpoint = configuration["AWS_ENDPOINT_URL"]
                        ?? Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
                    if (!string.IsNullOrWhiteSpace(envEndpoint))
                    {
                        opts.ServiceUrl = envEndpoint;
                    }
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton(sp =>
        {
            AwsPipelineOptions opts = sp.GetRequiredService<IOptions<AwsPipelineOptions>>().Value;
            return new PipelineSettings
            {
                BucketName = opts.RawInvoicesBucketName,
                MaxBatchFileSizeBytes = opts.MaxBatchFileSizeBytes,
                MaxWorkerBatchFileSizeBytes = opts.MaxWorkerBatchFileSizeBytes,
                MaxBatchItems = opts.MaxBatchItems,
                MaxItemConcurrency = opts.MaxItemConcurrency,
                IdempotencyTtlHours = opts.IdempotencyTtlHours,
                BatchJobRetentionDays = opts.BatchJobRetentionDays,
                PreSignedUrlExpirationMinutes = opts.PreSignedUrlExpirationMinutes,
                UseS3EventNotifications = opts.UseS3EventNotifications
            };
        });
        services.AddApplicationServices();

        services.AddSingleton<IAmazonS3>(sp =>
        {
            AwsPipelineOptions opts = sp.GetRequiredService<IOptions<AwsPipelineOptions>>().Value;
            var config = new AmazonS3Config
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(opts.Region)
            };

            if (!string.IsNullOrWhiteSpace(opts.ServiceUrl))
            {
                config.ServiceURL = opts.ServiceUrl;
                config.AuthenticationRegion = opts.Region;
            }

            if (opts.IsLocalEmulatorEndpoint)
            {
                config.ForcePathStyle = true;
            }

            BasicAWSCredentials? creds = ResolveLocalEmulatorCredentials(opts);
            return creds is not null ? new AmazonS3Client(creds, config) : new AmazonS3Client(config);
        });

        services.AddSingleton<IAmazonDynamoDB>(sp =>
        {
            AwsPipelineOptions opts = sp.GetRequiredService<IOptions<AwsPipelineOptions>>().Value;
            var config = new AmazonDynamoDBConfig
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(opts.Region)
            };

            if (!string.IsNullOrWhiteSpace(opts.ServiceUrl))
            {
                config.ServiceURL = opts.ServiceUrl;
                config.AuthenticationRegion = opts.Region;
            }

            BasicAWSCredentials? creds = ResolveLocalEmulatorCredentials(opts);
            return creds is not null ? new AmazonDynamoDBClient(creds, config) : new AmazonDynamoDBClient(config);
        });

        services.AddSingleton<IAmazonSQS>(sp =>
        {
            AwsPipelineOptions opts = sp.GetRequiredService<IOptions<AwsPipelineOptions>>().Value;
            var config = new AmazonSQSConfig
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(opts.Region)
            };

            if (!string.IsNullOrWhiteSpace(opts.ServiceUrl))
            {
                config.ServiceURL = opts.ServiceUrl;
                config.AuthenticationRegion = opts.Region;
            }

            BasicAWSCredentials? creds = ResolveLocalEmulatorCredentials(opts);
            return creds is not null ? new AmazonSQSClient(creds, config) : new AmazonSQSClient(config);
        });

        services.AddScoped<IInvoiceRepository, DynamoDbInvoiceRepository>();
        services.AddScoped<IBatchJobRepository, DynamoDbBatchJobRepository>();
        services.AddScoped<IIdempotencyStore, DynamoDbIdempotencyStore>();
        services.AddScoped<IObjectStorage, S3ObjectStorage>();
        services.AddSingleton<IMessageQueue, SqsMessageQueue>();
        services.AddScoped<IAwsResourceBootstrapper, AwsResourceBootstrapper>();

        return services;
    }

    private static BasicAWSCredentials? ResolveLocalEmulatorCredentials(AwsPipelineOptions opts)
    {
        return opts.IsLocalEmulatorEndpoint ? new BasicAWSCredentials("test", "test") : null;
    }
}
