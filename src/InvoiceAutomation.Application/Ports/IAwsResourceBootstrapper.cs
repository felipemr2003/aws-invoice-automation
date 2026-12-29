namespace InvoiceAutomation.Application.Ports;

public interface IAwsResourceBootstrapper
{
    Task EnsureResourcesAsync(CancellationToken cancellationToken = default);
}
