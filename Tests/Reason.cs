using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Xml;

namespace MyBrowser.Tests;

/// <summary>The service answered, but not with what the program needs. The text is a ready reason.</summary>
public sealed class Unexpected(string message) : Exception(message);

/// <summary>Whether the service works cannot be told from here (the site took the check for a robot).</summary>
public sealed class CannotTell(string message) : Exception(message);

/// <summary>The reason of a failure in plain words; in parentheses, what the system said.</summary>
public static class Reason
{
    /// <summary>The service could not be reached (unlike "refused" and "answered with the wrong thing").</summary>
    public static bool IsNetwork(Exception ex) => ex is OperationCanceledException or TimeoutException or HttpRequestException { StatusCode: null };

    public static string Of(Exception ex) => ex switch
    {
        Unexpected => ex.Message,
        OperationCanceledException or TimeoutException => "the service did not answer in time: it is down, very slow or blocked by the network",
        HttpRequestException { StatusCode: { } code } => Status(code),
        HttpRequestException h => Network(h) + $" ({Deepest(h)})",
        JsonException or XmlException or InvalidDataException or NullReferenceException or InvalidOperationException or KeyNotFoundException or FormatException =>
            $"the service answered, but the answer format changed — the program does not understand it ({ex.GetType().Name}: {ex.Message})",
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };

    public static string Status(HttpStatusCode code) => (int)code switch
    {
        401 or 403 => $"the service denied access (HTTP {(int)code}): it closed this address to outsiders or is blocking us",
        404 or 410 => $"the service no longer has this address (HTTP {(int)code}): it was removed or moved",
        429 => "too many requests (HTTP 429): the service limited us for a while, try later",
        400 or 405 or 415 or 422 => $"the service did not accept the request (HTTP {(int)code}): most likely its rules changed",
        >= 500 => $"breakage on the service side (HTTP {(int)code}), try later",
        _ => $"unexpected answer (HTTP {(int)code})",
    };

    private static string Network(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "the service address does not resolve: no internet, a DNS failure or the address was removed",
        HttpRequestError.ConnectionError => "could not connect: the service is down or blocked by the network",
        HttpRequestError.SecureConnectionError => "the secure connection was cut: this is usually how provider blocking looks, less often an antivirus or VPN",
        HttpRequestError.ProxyTunnelError => "the proxy or VPN does not let through to the service",
        _ => "the connection broke: the service is down or blocked by the network",
    };

    private static string Deepest(Exception ex)
    {
        while (ex.InnerException is { } inner) ex = inner;
        return ex.Message;
    }
}
