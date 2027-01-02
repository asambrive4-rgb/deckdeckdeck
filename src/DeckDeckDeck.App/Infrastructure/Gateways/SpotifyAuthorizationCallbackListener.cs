// 역할: 스포티파이 로그인 후 브라우저로부터 전달되는 인증 응답을 수신하는 로컬 웹 수신기를 담당합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

internal interface ISpotifyAuthorizationCallbackListener
{
    Task<SpotifyAuthorizationCallbackResult> WaitForCallbackAsync(
        Uri redirectUri,
        string expectedState,
        CancellationToken cancellationToken);
}

internal sealed record SpotifyAuthorizationCallbackResult(
    bool Succeeded,
    string? Code = null,
    string? ErrorMessage = null);

internal sealed class SpotifyAuthorizationCallbackListener : ISpotifyAuthorizationCallbackListener
{
    private static readonly TimeSpan DefaultCallbackTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PerConnectionReadTimeout = TimeSpan.FromSeconds(5);

    public async Task<SpotifyAuthorizationCallbackResult> WaitForCallbackAsync(
        Uri redirectUri,
        string expectedState,
        CancellationToken cancellationToken)
    {
        TcpListener? listener = null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultCallbackTimeout);
        var effectiveToken = timeoutCts.Token;
        var resultTcs = new TaskCompletionSource<SpotifyAuthorizationCallbackResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            listener = new TcpListener(IPAddress.Loopback, redirectUri.Port);
            listener.Start();

            // Chrome/Edge의 유휴 사전연결(preconnect)이 실제 콜백을 막지 않도록 연결별 5초 타임아웃과 병렬 처리를 적용한다.
            var acceptLoop = Task.Run(async () =>
            {
                while (!effectiveToken.IsCancellationRequested && !resultTcs.Task.IsCompleted)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(effectiveToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException ex)
                    {
                        if (!resultTcs.Task.IsCompleted)
                        {
                            resultTcs.TrySetException(ex);
                        }

                        break;
                    }

                    _ = HandleClientAsync(client, redirectUri, expectedState, resultTcs, effectiveToken);
                }
            }, CancellationToken.None);

            using var registration = effectiveToken.Register(() =>
                resultTcs.TrySetCanceled(effectiveToken));

            var result = await resultTcs.Task.ConfigureAwait(false);
            timeoutCts.Cancel();
            listener.Stop();
            _ = acceptLoop;
            return result;
        }
        catch (OperationCanceledException)
        {
            return new SpotifyAuthorizationCallbackResult(
                false,
                ErrorMessage: cancellationToken.IsCancellationRequested
                    ? "Spotify 연결이 취소되었습니다."
                    : "Spotify 인증 대기 시간이 초과되었습니다. 다시 시도해 주세요.");
        }
        catch (SocketException)
        {
            return new SpotifyAuthorizationCallbackResult(
                false,
                ErrorMessage: "Spotify 콜백 포트를 열 수 없습니다. 잠시 후 다시 시도해 주세요.");
        }
        finally
        {
            listener?.Stop();
        }
    }

    private static async Task HandleClientAsync(
        TcpClient client,
        Uri redirectUri,
        string expectedState,
        TaskCompletionSource<SpotifyAuthorizationCallbackResult> resultTcs,
        CancellationToken outerToken)
    {
        try
        {
            using (client)
            using (var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken))
            {
                connectionCts.CancelAfter(PerConnectionReadTimeout);
                var token = connectionCts.Token;

                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                // 브라우저가 ERR_CONNECTION_RESET을 표시하지 않도록 요청 헤더 끝까지 소비한다.
                await DrainHeadersAsync(reader, token).ConfigureAwait(false);

                if (IsIgnoredAuxiliaryRequest(redirectUri, requestLine))
                {
                    await WriteNotFoundResponseAsync(stream, token).ConfigureAwait(false);
                    TryShutdownSend(client);
                    return;
                }

                var result = ParseRequestLine(redirectUri, requestLine, expectedState);
                await WriteBrowserResponseAsync(stream, result.Succeeded, token).ConfigureAwait(false);
                TryShutdownSend(client);

                resultTcs.TrySetResult(result);
            }
        }
        catch
        {
            // 빈 사전연결 타임아웃·중단된 보조 요청은 무시하고 실제 콜백 대기를 유지한다.
        }
    }

    private static async Task DrainHeadersAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 64; i++)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(line))
            {
                break;
            }
        }
    }

    private static bool IsIgnoredAuxiliaryRequest(Uri redirectUri, string requestLine)
    {
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !Uri.TryCreate(redirectUri, parts[1], out var requestUri))
        {
            return false;
        }

        if (requestUri.AbsolutePath.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var expectedPath = redirectUri.AbsolutePath.TrimEnd('/');
        var actualPath = requestUri.AbsolutePath.TrimEnd('/');
        return !string.Equals(expectedPath, actualPath, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteNotFoundResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        var response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(response, cancellationToken);
    }

    private static void TryShutdownSend(TcpClient client)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch
        {
        }
    }

    private static SpotifyAuthorizationCallbackResult ParseRequestLine(
        Uri redirectUri,
        string? requestLine,
        string expectedState)
    {
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return new SpotifyAuthorizationCallbackResult(false, ErrorMessage: "Spotify 인증 응답을 읽지 못했습니다.");
        }

        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return new SpotifyAuthorizationCallbackResult(false, ErrorMessage: "Spotify 인증 응답 형식이 올바르지 않습니다.");
        }

        if (!Uri.TryCreate(redirectUri, parts[1], out var callbackUri))
        {
            return new SpotifyAuthorizationCallbackResult(false, ErrorMessage: "Spotify 인증 주소를 해석하지 못했습니다.");
        }

        var query = ParseQuery(callbackUri.Query);
        if (!query.TryGetValue("state", out var state) || !string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            return new SpotifyAuthorizationCallbackResult(false, ErrorMessage: "Spotify 인증 상태값이 일치하지 않습니다.");
        }

        if (query.TryGetValue("error", out var error))
        {
            return new SpotifyAuthorizationCallbackResult(false, ErrorMessage: $"Spotify 인증이 거부되었습니다: {error}");
        }

        return query.TryGetValue("code", out var code) && !string.IsNullOrWhiteSpace(code)
            ? new SpotifyAuthorizationCallbackResult(true, Code: code)
            : new SpotifyAuthorizationCallbackResult(false, ErrorMessage: "Spotify 인증 코드를 받지 못했습니다.");
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmedQuery = query.TrimStart('?');
        if (string.IsNullOrWhiteSpace(trimmedQuery))
        {
            return values;
        }

        foreach (var pair in trimmedQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = pair.IndexOf('=');
            var key = separatorIndex >= 0 ? pair[..separatorIndex] : pair;
            var value = separatorIndex >= 0 ? pair[(separatorIndex + 1)..] : string.Empty;
            values[WebUtility.UrlDecode(key)] = WebUtility.UrlDecode(value);
        }

        return values;
    }

    private static async Task WriteBrowserResponseAsync(
        Stream stream,
        bool succeeded,
        CancellationToken cancellationToken)
    {
        var title = succeeded ? "Spotify connected" : "Spotify connection failed";
        var body = succeeded
            ? "Spotify connection is complete. You can return to DeckDeckDeck."
            : "Spotify connection failed. Please return to DeckDeckDeck and try again.";
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{title}</title></head><body>{body}</body></html>";
        var payload = Encoding.UTF8.GetBytes(html);
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }
}

