using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Alo.Client.Services;

internal sealed partial class AloApi
{
    private readonly HttpClient? fileHttp;
    internal bool HasFileTransport => fileHttp != null;

    internal async Task UploadFileAsync(string action, byte[] prefix, Stream source, long length,
        string token, Action markDispatched, Action<long>? onWritten, CancellationToken ct)
    {
        using var request = FileRequest(action, token);
        request.Content = new StreamingUploadContent(source, prefix, length, ct, onWritten);
        ct.ThrowIfCancellationRequested();
        markDispatched();
        using var response = await SendFileAsync(request, ct).ConfigureAwait(false);
        using var json = await ReadSmallFileJsonAsync(response, ct).ConfigureAwait(false);
        ApiProjection.RequireEmptyAck(json.RootElement);
    }

    internal async Task DownloadFileAsync(string action, object data, long expectedBytes, Stream destination,
        string token, Action<long, long?>? onRead, CancellationToken ct)
    {
        using var request = FileRequest(action, token);
        request.Content = JsonContent.Create(data);
        await request.Content.LoadIntoBufferAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        using var response = await SendFileAsync(request, ct).ConfigureAwait(false);
        CheckFileEnvelope(response);
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await BoundedDownload.DecodeAsync(body, response.Content.Headers.ContentLength,
            expectedBytes, destination, onRead, ct).ConfigureAwait(false);
    }

    private static HttpRequestMessage FileRequest(string action, string token) =>
        new(HttpMethod.Post, "api/" + action)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
        };

    private async Task<HttpResponseMessage> SendFileAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await fileHttp!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            string? error = null;
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                try
                {
                    using var document = await ReadSmallFileJsonAsync(response, ct).ConfigureAwait(false);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                        root.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.String)
                        error = value.GetString();
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or HttpRequestException or
                    OperationCanceledException)
                {
                    // The status remains known even when its error envelope cannot be read.
                }
            }
            if (response.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(error))
                throw new FileRejectedException("Сервер отклонил вложение.");
            throw new AloApiException(response.StatusCode,
                response.StatusCode == HttpStatusCode.Unauthorized && error == "Войдите заново",
                "Ошибка сервера при передаче файла.");
        }
    }

    private static void CheckFileEnvelope(HttpResponseMessage response)
    {
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentEncoding.Count != 0)
            throw new InvalidDataException("Неверный формат HTTP-ответа.");
    }

    private static async Task<JsonDocument> ReadSmallFileJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        CheckFileEnvelope(response);
        int cap = FilePolicy.MaxErrorEnvelope;
        var declared = response.Content.Headers.ContentLength;
        if (declared is <= 0 || declared > cap) throw new InvalidDataException("Неверный размер HTTP-ответа.");
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[cap + 1];
        int count = 0;
        while (count < buffer.Length)
        {
            int read = await body.ReadAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
        }
        if (count > cap || (declared.HasValue && count != declared.Value))
            throw new InvalidDataException("Неверный размер HTTP-ответа.");
        return JsonDocument.Parse(buffer.AsMemory(0, count));
    }
}
