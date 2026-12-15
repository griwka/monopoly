using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Alo.Client.Services;

internal sealed partial class AloApi : IDisposable
{
    private readonly HttpClient http;
    public string? Token { get; set; }
    public AloApi(Uri address, X509Certificate2? root = null)
    {
        http = new HttpClient(CreateHandler(address, root)) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
        var files = CreateHandler(address, root);
        files.MaxConnectionsPerServer = 1;
        fileHttp = new HttpClient(files) { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };
    }

    private static HttpClientHandler CreateHandler(Uri address, X509Certificate2? root)
    {
        if (root == null && !(address.IsLoopback && address.Scheme == "http"))
            throw new ArgumentException("Для удалённого сервера нужен сертификат Alo.");
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (address.IsLoopback && address.Scheme == "http") handler.UseProxy = false;
        if (root != null)
        {
            if (address.Scheme != "https") throw new ArgumentException("Требуется HTTPS.");
            handler.ServerCertificateCustomValidationCallback = (_, certificate, supplied, errors) =>
            {
                if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                if (supplied != null)
                    foreach (var item in supplied.ChainElements) chain.ChainPolicy.ExtraStore.Add(item.Certificate);
                return chain.Build(certificate);
            };
        }
        return handler;
    }

    internal AloApi(HttpMessageHandler testHandler, HttpMessageHandler? fileHandler = null)
    {
        http = new HttpClient(testHandler) { BaseAddress = new Uri("http://127.0.0.1/"), Timeout = TimeSpan.FromSeconds(15) };
        if (fileHandler != null)
            fileHttp = new HttpClient(fileHandler) { BaseAddress = http.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
    }

    public Task<JsonElement> Call(string action, object? data = null, CancellationToken ct = default)
        => CallWithToken(action, data, Token, ct);

    internal async Task<JsonElement> CallWithToken(string action, object? data, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/" + action);
        request.Content = JsonContent.Create(data ?? new {}, options: JsonSerializerOptions.Default);
        // The current Python server reads exactly Content-Length bytes.
        await request.Content.LoadIntoBufferAsync();
        ct.ThrowIfCancellationRequested();
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request,
            action == "state" ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            string? message = null;
            bool invalidToken = false;
            try
            {
                var body = action == "state" ? await ReadLimitedState(response.Content, ct).ConfigureAwait(false)
                    : await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.String)
                    message = error.GetString();
                invalidToken = token != null && response.StatusCode == HttpStatusCode.Unauthorized
                    && string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                    && message == "Войдите заново" && body.EnumerateObject().Count() == 1;
            }
            catch (JsonException) { /* HTTP status remains authoritative without a JSON error body. */ }
            throw new AloApiException(response.StatusCode, invalidToken, message ?? "Ошибка сервера");
        }
        return action == "state" ? await ReadLimitedState(response.Content, ct).ConfigureAwait(false)
            : await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
    }
    private static async Task<JsonElement> ReadLimitedState(HttpContent content, CancellationToken ct)
    {
        const int limit = 8 * 1024 * 1024;
        if (content.Headers.ContentLength > limit) throw new JsonException("Alo state exceeds its size limit.");
        using var buffer = new MemoryStream();
        using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var block = new byte[32 * 1024];
        int count;
        while ((count = await source.ReadAsync(block, ct).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > limit) throw new JsonException("Alo state exceeds its size limit.");
            buffer.Write(block, 0, count);
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    public void Dispose()
    {
        fileHttp?.Dispose();
        http.Dispose();
    }
}

internal sealed class AloApiException(HttpStatusCode status, bool invalidToken, string message)
    : HttpRequestException(message, null, status)
{
    internal bool InvalidToken { get; } = invalidToken;
}
