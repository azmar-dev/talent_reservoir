using QRCoder;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>Server-side QR rendering (doc 06 §3): the secret never goes to a third-party QR service.</summary>
public static class QrCodes
{
    public static string SvgDataUrl(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(5);
        return "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
    }
}
