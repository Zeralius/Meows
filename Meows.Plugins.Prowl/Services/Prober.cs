using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Meows.Plugins.Prowl.Services;

public enum Trouble
{
    None,

    /// <summary>Nothing came back in time, or the connection was refused.</summary>
    NoAnswer,

    /// <summary>The name leads nowhere.</summary>
    NoSuchHost,

    /// <summary>It answered, with an error of its own.</summary>
    BadAnswer,

    /// <summary>The certificate has run out, is for another name, or is signed by nobody this PC trusts.</summary>
    Certificate,
}

/// <summary>What one check found.</summary>
/// <param name="Detail">The status code, or the system's words for what went wrong.</param>
/// <param name="CertificateUntil">When the certificate runs out, for a secure web address.</param>
public sealed record Finding(Trouble Trouble, string Detail = "", int Milliseconds = 0, DateTime? CertificateUntil = null)
{
    public bool IsUp => Trouble == Trouble.None;
}

/// <summary>
/// Knocks once. It sends nothing but the request itself: no name, no password, no cookie, and it
/// reads no more of a page than its first line.
/// </summary>
public static class Prober
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <param name="ownCertificate">The address uses a certificate its owner made. Who signed it is then not asked, only until when it holds.</param>
    public static async Task<Finding> CheckAsync(Address address, bool ownCertificate, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Patience);
        try
        {
            return address.Kind switch
            {
                CheckKind.Web => await Web(address.Url!, ownCertificate, limit.Token).ConfigureAwait(false),
                CheckKind.Port => await Port(address, limit.Token).ConfigureAwait(false),
                _ => await Knock(address.Host, limit.Token).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new Finding(Trouble.NoAnswer);
        }
        catch (Exception ex) when (ex is SocketException or HttpRequestException or PingException or IOException)
        {
            var socket = ex as SocketException ?? ex.InnerException as SocketException;
            return new Finding(socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? Trouble.NoSuchHost : Trouble.NoAnswer,
                (socket ?? ex.InnerException ?? ex).Message);
        }
    }

    private static async Task<Finding> Web(Uri url, bool ownCertificate, CancellationToken token)
    {
        DateTime? until = null;
        var refused = false;
        using var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (certificate is not null)
                        until = new X509Certificate2(certificate).NotAfter;
                    refused = ownCertificate ? until is null || until < DateTime.Now : errors != SslPolicyErrors.None;
                    return !refused;
                },
            },
        };
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            // A page that wants a login, or sends you somewhere else, is a server at work.
            var fine = code < 400 || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            return new Finding(fine ? Trouble.None : Trouble.BadAnswer, code.ToString(), (int)watch.ElapsedMilliseconds, until);
        }
        catch (HttpRequestException) when (refused)
        {
            return new Finding(Trouble.Certificate, "", (int)watch.ElapsedMilliseconds, until);
        }
    }

    private static async Task<Finding> Port(Address address, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port, token).ConfigureAwait(false);
        return new Finding(Trouble.None, "", (int)watch.ElapsedMilliseconds);
    }

    private static async Task<Finding> Knock(string host, CancellationToken token)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(5), cancellationToken: token).ConfigureAwait(false);
        return reply.Status == IPStatus.Success
            ? new Finding(Trouble.None, "", (int)reply.RoundtripTime)
            : new Finding(Trouble.NoAnswer, reply.Status.ToString());
    }
}
