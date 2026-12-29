using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace InvoiceAutomation.IntegrationTests;

public sealed class AwsEmulatorFixture : IAsyncLifetime
{
    private Process? _motoProcess;

    public string ServiceUrl { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        string? externalEndpoint = Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
        if (!string.IsNullOrWhiteSpace(externalEndpoint))
        {
            ServiceUrl = externalEndpoint.TrimEnd('/');
            return;
        }

        string motoExe = FindMotoServerExecutable();
        int port = GetFreeTcpPort();
        ServiceUrl = $"http://127.0.0.1:{port}";

        var startInfo = new ProcessStartInfo
        {
            FileName = motoExe,
            Arguments = $"-H 127.0.0.1 -p {port}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        _motoProcess = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start moto_server from '{motoExe}'.");

        var stderrTail = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _motoProcess.OutputDataReceived += (_, _) => { };
        _motoProcess.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderrTail.Enqueue(e.Data);
                while (stderrTail.Count > 50)
                {
                    stderrTail.TryDequeue(out string? _);
                }
            }
        };
        _motoProcess.BeginOutputReadLine();
        _motoProcess.BeginErrorReadLine();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_motoProcess.HasExited)
            {
                string stderr = string.Join(Environment.NewLine, stderrTail);
                throw new InvalidOperationException($"moto_server exited prematurely: {stderr}");
            }

            try
            {
                using HttpResponseMessage response = await http.GetAsync($"{ServiceUrl}/moto-api/");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out waiting for moto_server at {ServiceUrl}.");
    }

    public Task DisposeAsync()
    {
        if (_motoProcess is not null)
        {
            try
            {
                if (!_motoProcess.HasExited)
                {
                    _motoProcess.Kill(entireProcessTree: true);
                    _motoProcess.WaitForExit(3000);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
            finally
            {
                _motoProcess.Dispose();
            }
        }

        return Task.CompletedTask;
    }

    private static string FindMotoServerExecutable()
    {
        string exeName = OperatingSystem.IsWindows() ? "moto_server.exe" : "moto_server";
        string binFolder = OperatingSystem.IsWindows() ? "Scripts" : "bin";

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, ".venv", binFolder, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return exeName;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
