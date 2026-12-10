// Request/response idioms in the style of ASP.NET Core middleware and HttpClient callers.
using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Patina;

namespace Corpus.AspNetCore;

internal sealed class FakeContext
{
    public Stream RequestBody { get; set; } = Stream.Null;

    public Stream ResponseBody { get; set; } = Stream.Null;
}

internal sealed class BufferingMiddleware
{
    private readonly Func<FakeContext, Task> _next;

    public BufferingMiddleware(Func<FakeContext, Task> next)
    {
        _next = next;
    }

    public async Task InvokeAsync(FakeContext context)
    {
        Stream original = context.ResponseBody;
        using var buffer = new MemoryStream();
        context.ResponseBody = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
            buffer.Position = 0;
            await buffer.CopyToAsync(original).ConfigureAwait(false);
        }
        finally
        {
            context.ResponseBody = original;
        }
    }

    public static async Task<string> ReadBodyAsync(FakeContext context)
    {
        // The request body belongs to the server: borrow it and leave it open.
        using var reader = new StreamReader(context.RequestBody, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }
}

internal sealed class ApiClient
{
    private readonly HttpClient _http;

    public ApiClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<T?> GetJsonAsync<T>(string url, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(body, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> PingAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await _http.SendAsync(request).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public async Task UploadAsync(string url, string path)
    {
        await using var file = File.OpenRead(path);
        using var content = new StreamContent(Own.Move(file), 81920); // Patina: Own.Move added (PAT010)
        using var response = await _http.PostAsync(url, content).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<string> WithTimeoutAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        return await _http.GetStringAsync(url, cts.Token).ConfigureAwait(false);
    }
}
