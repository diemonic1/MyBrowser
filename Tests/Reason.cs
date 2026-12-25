using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Xml;

namespace MyBrowser.Tests;

/// <summary>Сервис ответил, но не тем, что нужно программе. Текст — готовая причина.</summary>
public sealed class Unexpected(string message) : Exception(message);

/// <summary>Понять, работает ли сервис, отсюда нельзя (сайт принял проверку за робота).</summary>
public sealed class CannotTell(string message) : Exception(message);

/// <summary>Причина сбоя обычными словами; в скобках — что сказала система.</summary>
public static class Reason
{
    /// <summary>До сервиса не достучались (в отличие от «ответил отказом» и «ответил не тем»).</summary>
    public static bool IsNetwork(Exception ex) => ex is OperationCanceledException or TimeoutException or HttpRequestException { StatusCode: null };

    public static string Of(Exception ex) => ex switch
    {
        Unexpected => ex.Message,
        OperationCanceledException or TimeoutException => "сервис не ответил вовремя: лежит, сильно тормозит или его блокирует сеть",
        HttpRequestException { StatusCode: { } code } => Status(code),
        HttpRequestException h => Network(h) + $" ({Deepest(h)})",
        JsonException or XmlException or InvalidDataException or NullReferenceException or InvalidOperationException or KeyNotFoundException or FormatException =>
            $"сервис ответил, но формат ответа изменился — программа его не понимает ({ex.GetType().Name}: {ex.Message})",
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };

    public static string Status(HttpStatusCode code) => (int)code switch
    {
        401 or 403 => $"сервис отказал в доступе (HTTP {(int)code}): закрыл этот адрес для посторонних или блокирует нас",
        404 or 410 => $"такого адреса у сервиса больше нет (HTTP {(int)code}): его убрали или перенесли",
        429 => "слишком много запросов (HTTP 429): сервис временно ограничил нас, попробуйте позже",
        400 or 405 or 415 or 422 => $"сервис не принял запрос (HTTP {(int)code}): скорее всего, изменились его правила",
        >= 500 => $"поломка на стороне сервиса (HTTP {(int)code}), попробуйте позже",
        _ => $"неожиданный ответ (HTTP {(int)code})",
    };

    private static string Network(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "адрес сервиса не находится: нет интернета, сбой DNS или адрес убрали",
        HttpRequestError.ConnectionError => "не удалось подключиться: сервис лежит или его блокирует сеть",
        HttpRequestError.SecureConnectionError => "защищённое соединение оборвано: обычно так выглядит блокировка у провайдера, реже — антивирус или VPN",
        HttpRequestError.ProxyTunnelError => "прокси или VPN не пропускает к сервису",
        _ => "соединение оборвалось: сервис лежит или его блокирует сеть",
    };

    private static string Deepest(Exception ex)
    {
        while (ex.InnerException is { } inner) ex = inner;
        return ex.Message;
    }
}
