using InvoiceAutomation.Application.Options;
using InvoiceAutomation.Application.UseCases;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InvoiceAutomation.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplicationServices(
        this IServiceCollection services,
        PipelineSettings? settings = null)
    {
        if (settings is not null)
        {
            services.AddSingleton(settings);
        }
        else
        {
            services.TryAddSingleton(new PipelineSettings());
        }

        services.AddScoped<CreateInvoiceUseCase>();
        services.AddScoped<UploadBatchUseCase>();
        services.AddScoped<RequestBatchUploadUrlUseCase>();
        services.AddScoped<ProcessBatchFileUseCase>();
        services.AddScoped<QueryInvoicesUseCase>();
        services.AddScoped<QueryBatchJobsUseCase>();
        services.AddScoped<DeadLetterQueueUseCase>();

        return services;
    }
}
