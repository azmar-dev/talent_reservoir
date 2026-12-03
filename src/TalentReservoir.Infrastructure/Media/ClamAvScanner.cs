using nClam;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Media;

/// <summary>clamd INSTREAM over TCP. Anything but a clean or infected verdict is an error (fail closed).</summary>
public sealed class ClamAvScanner(TalentReservoirSettings settings) : IVirusScanner
{
    public async Task<ScanVerdict> ScanAsync(byte[] content, CancellationToken ct)
    {
        ClamScanResult result;
        try
        {
            var client = new ClamClient(settings.Clamd.Host, settings.Clamd.Port) { MaxStreamSize = content.LongLength + 1 };
            result = await client.SendAndScanFileAsync(content, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new VirusScanException("clamd unreachable.", e);
        }
        return result.Result switch
        {
            ClamScanResults.Clean => new ScanVerdict(true, null),
            ClamScanResults.VirusDetected => new ScanVerdict(false, result.InfectedFiles?.FirstOrDefault()?.VirusName?.Trim()),
            _ => throw new VirusScanException($"clamd gave no verdict ({result.Result})."),
        };
    }
}
