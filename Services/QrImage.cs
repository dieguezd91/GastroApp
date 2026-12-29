using QRCoder;

namespace GastroApp.Services;

/// <summary>A QR code as an image that needs no other request, so it also prints.</summary>
public static class QrImage
{
    public static string DataUri(string text, int pixelsPerModule = 12) =>
        $"data:image/png;base64,{Convert.ToBase64String(PngByteQRCodeHelper.GetQRCode(text, QRCodeGenerator.ECCLevel.M, pixelsPerModule))}";
}
