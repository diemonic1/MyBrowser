using System.Text;

namespace MyBrowser;

/// <summary>Адреса поиска по картинке (Яндекс Картинки, Google Lens). Открывает их MainWindow.ImageSearch.cs.</summary>
public static class ImageSearch
{
    public const string YandexPage = "https://yandex.ru/images/";

    public static string YandexByAddress(string image) => YandexPage + "search?rpt=imageview&url=" + Uri.EscapeDataString(image);
    public static string GoogleByAddress(string image) => "https://lens.google.com/uploadbyurl?url=" + Uri.EscapeDataString(image);

    /// <summary>Форма с картинкой, как её отправляет Chrome в «Найти через Google».</summary>
    public static (string Url, string ContentType, byte[] Body) GoogleUpload(byte[] png, int width, int height)
    {
        var boundary = "----MyBrowser" + Guid.NewGuid().ToString("N");
        var body = new MemoryStream();
        void Text(string s) => body.Write(Encoding.UTF8.GetBytes(s));
        Text($"--{boundary}\r\nContent-Disposition: form-data; name=\"encoded_image\"; filename=\"image.png\"\r\nContent-Type: image/png\r\n\r\n");
        body.Write(png);
        Text($"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"processed_image_dimensions\"\r\n\r\n{width},{height}");
        Text($"\r\n--{boundary}--\r\n");
        return ("https://lens.google.com/v3/upload?ep=ccm&re=dcsp&s=4&hl=" + L.Web + "&st=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "multipart/form-data; boundary=" + boundary, body.ToArray());
    }
}
