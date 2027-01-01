using EnviousWispr.Core.Localization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EnviousWispr.Core.Networking;

/// <summary>
/// The one listener for a browser sign-in's answer: a free port on 127.0.0.1, one accepted request, and a page that
/// says to return to the app. ChatGPT and Notion both use it.
/// </summary>
public sealed class LoopbackSignInListener : IAsyncDisposable, IDisposable
{
    internal static string SuccessHtml =>
        "<!DOCTYPE html><html lang=\"" + Loc.Language + "\"><head><meta charset=\"utf-8\">" +
        "<title>EnviousWispr</title>" +
        "<style>body{font-family:system-ui,-apple-system,Segoe UI,sans-serif;background:#111318;color:#f5f7fa;" +
        "display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0}" +
        ".card{max-width:420px;padding:32px;border-radius:12px;background:#1a1e26;text-align:center}" +
        "h1{font-size:20px;margin:0 0 12px}p{font-size:14px;color:#b8c0cc;margin:0;line-height:1.5}</style>" +
        "</head><body><div class=\"card\"><h1>" + WebUtility.HtmlEncode(Loc.T("Return to EnviousWispr")) + "</h1>" +
        "<p>" + WebUtility.HtmlEncode(Loc.T("You can close this browser tab and return to EnviousWispr.")) + "</p>" +
        "</div></body></html>";

    private readonly TcpListener _listener;
    private readonly Func<Uri, bool> _shouldAccept;
    private readonly TaskCompletionSource<Uri> _callbackCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _acceptLoop;
    private int _disposed;

    /// <param name="shouldAccept">Says whether a request is the answer awaited; any other gets "not found".</param>
    /// <param name="callbackPath">The path the sign-in service sends the browser back to.</param>
    public LoopbackSignInListener(Func<Uri, bool> shouldAccept, string callbackPath = "/auth/callback")
    {
        ArgumentNullException.ThrowIfNull(shouldAccept);
        _shouldAccept = shouldAccept;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        RedirectUri = new Uri($"http://127.0.0.1:{Port}{callbackPath}");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public Uri RedirectUri { get; }

    public Task<Uri> WaitForCallbackAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken == default)
        {
            return _callbackCompletion.Task;
        }

        return WaitWithCancellationAsync(cancellationToken);
    }

    private async Task<Uri> WaitWithCancellationAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<Uri>)state!).TrySetCanceled(),
            _callbackCompletion);
        return await _callbackCompletion.Task.ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested && !_callbackCompletion.Task.IsCompleted)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                await HandleClientAsync(client).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _callbackCompletion.TrySetException(exception);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using var clientScope = client;
        client.ReceiveTimeout = 5000;
        client.SendTimeout = 5000;

        await using var stream = client.GetStream();
        var requestLine = await ReadRequestLineAsync(stream, _lifetime.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return;
        }

        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WriteNotFoundAsync(stream, _lifetime.Token).ConfigureAwait(false);
            return;
        }

        if (!Uri.TryCreate($"http://127.0.0.1:{Port}{parts[1]}", UriKind.Absolute, out var callbackUri))
        {
            await WriteNotFoundAsync(stream, _lifetime.Token).ConfigureAwait(false);
            return;
        }

        if (!_shouldAccept(callbackUri))
        {
            await WriteNotFoundAsync(stream, _lifetime.Token).ConfigureAwait(false);
            return;
        }

        await WriteSuccessPageAsync(stream, _lifetime.Token).ConfigureAwait(false);
        _callbackCompletion.TrySetResult(callbackUri);
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var builder = new StringBuilder();
        var totalBytes = 0;
        while (totalBytes < 16_384)
        {
            int bytesRead;
            try
            {
                bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
            {
                return null;
            }

            if (bytesRead <= 0)
            {
                break;
            }

            totalBytes += bytesRead;
            builder.Append(Encoding.ASCII.GetString(buffer, 0, bytesRead));
            var content = builder.ToString();
            if (content.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var lineEnd = content.IndexOf("\r\n", StringComparison.Ordinal);
                return lineEnd >= 0 ? content[..lineEnd] : content;
            }

            var firstLineEnd = content.IndexOf("\r\n", StringComparison.Ordinal);
            if (firstLineEnd >= 0 && totalBytes >= 8192)
            {
                return content[..firstLineEnd];
            }
        }

        var partial = builder.ToString();
        var eol = partial.IndexOf("\r\n", StringComparison.Ordinal);
        return eol >= 0 ? partial[..eol] : partial;
    }

    private static async Task WriteNotFoundAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        const string response =
            "HTTP/1.1 404 Not Found\r\n" +
            "Content-Length: 0\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(response);
        try
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
        {
        }
    }

    private static async Task WriteSuccessPageAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(SuccessHtml);
        var headers =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        try
        {
            await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        try
        {
            _listener.Stop();
            _listener.Dispose();
        }
        catch (SocketException)
        {
        }

        _callbackCompletion.TrySetCanceled();
        _lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
            }

            _acceptLoop = null;
        }
    }
}
