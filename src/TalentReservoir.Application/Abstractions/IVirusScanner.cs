namespace TalentReservoir.Application.Abstractions;

/// <summary>ClamAV (clamd INSTREAM). Worker only: the API is not on the sandbox network (ADR 0004, 0005).</summary>
public interface IVirusScanner
{
    /// <exception cref="VirusScanException">The scanner could not give a verdict: callers must fail closed.</exception>
    Task<ScanVerdict> ScanAsync(byte[] content, CancellationToken ct);
}

public sealed record ScanVerdict(bool Clean, string? Signature);

public sealed class VirusScanException(string message, Exception? inner = null) : Exception(message, inner);
