using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Avalonia.Headless.XUnit;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Prowl.Services;
using Meows.Plugins.Prowl.ViewModels;

namespace Meows.Tests;

/// <summary>
/// Prowl is only worth having if red means red, so what is tested is that a blip, a login page or
/// this PC being offline is not an outage, and that a real one goes up once and comes down again.
/// </summary>
public sealed class ProwlTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prowl-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    [Theory]
    [InlineData("https://example.com/a", CheckKind.Web, "example.com", 443)]
    [InlineData("http://nas:8080", CheckKind.Web, "nas", 8080)]
    [InlineData(" nas:22 ", CheckKind.Port, "nas", 22)]
    [InlineData("192.168.1.4", CheckKind.Ping, "192.168.1.4", 0)]
    [InlineData("[::1]:22", CheckKind.Port, "::1", 22)]
    [InlineData("::1", CheckKind.Ping, "::1", 0)]
    public void What_an_address_looks_like_decides_how_it_is_checked(string typed, CheckKind kind, string host, int port)
    {
        var address = Address.Parse(typed)!;
        Assert.Equal((kind, host, port), (address.Kind, address.Host, address.Port));
    }

    [Theory]
    [InlineData("")]
    [InlineData("my server")]
    [InlineData("nas:99999")]
    [InlineData("nas:")]
    [InlineData("ftp://nas")]
    [InlineData("https://me:secret@example.com")]
    public void What_is_no_address_or_carries_a_password_is_refused(string typed) => Assert.Null(Address.Parse(typed));

    [Theory]
    [InlineData("sftp://me@nas/srv/foundry", "nas:22")]
    [InlineData("sftp://me@nas:2222/srv", "nas:2222")]
    [InlineData(@"\\nas\foundry", "nas:445")]
    [InlineData(@"Z:\foundry", null)]
    [InlineData(null, null)]
    public void The_server_from_the_settings_becomes_something_to_check(string? where, string? address) =>
        Assert.Equal(address, Address.OfServer(where));

    private sealed class World
    {
        public Dictionary<string, Queue<Finding>> Next { get; } = [];

        public int Knocks { get; private set; }

        public Task<Finding> Check(Address address, bool own, CancellationToken token)
        {
            lock (Next)
            {
                Knocks++;
                return Task.FromResult(Next.TryGetValue(address.Host, out var queue) && queue.Count > 0 ? queue.Dequeue() : new Finding(Trouble.None, "", 5));
            }
        }

        public void Down(string host, int knocks = 2, Trouble trouble = Trouble.NoAnswer) =>
            Next[host] = new Queue<Finding>(Enumerable.Repeat(new Finding(trouble), knocks));
    }

    private (ProwlViewModel Model, World World, FakeHost Host) Ready(bool connected = true, params string[] addresses)
    {
        var world = new World();
        var host = new FakeHost(_root);
        var model = new ProwlViewModel(host, world.Check, () => connected, TimeSpan.Zero);
        foreach (var address in addresses)
        {
            model.NewAddress = address;
            model.AddCommand.Execute(null);
        }
        return (model, world, host);
    }

    [AvaloniaFact]
    public async Task An_outage_goes_up_once_and_comes_down_by_itself()
    {
        var (model, world, host) = Ready(true, "a", "b");
        using (model)
        {
            await model.LookAsync(default);
            Assert.Empty(host.Conditions);
            Assert.False(model.Glance()!.IsTrouble);

            world.Down("a", 4);
            await model.LookAsync(default);
            var since = model.Targets[0].Since;
            await model.LookAsync(default);
            Assert.Equal("down:" + model.Targets[0].Target.Id, Assert.Single(host.Conditions).Key);
            Assert.Equal(since, model.Targets[0].Since);
            Assert.True(model.Glance()!.IsTrouble);

            await model.LookAsync(default);
            Assert.Empty(host.Conditions);
            Assert.Equal(["down", "back"], host.Store.Events.Select(e => e.Kind));
        }
    }

    [AvaloniaFact]
    public async Task One_lost_knock_is_not_an_outage()
    {
        var (model, world, host) = Ready(true, "a", "b");
        using (model)
        {
            world.Down("a", 1);
            await model.LookAsync(default);
            Assert.True(model.Targets[0].IsUp);
            Assert.Empty(host.Conditions);
            Assert.Equal(3, world.Knocks);
        }
    }

    [AvaloniaFact]
    public async Task Nothing_answering_at_all_is_one_warning_about_this_end()
    {
        var (model, world, host) = Ready(true, "a", "b");
        using (model)
        {
            await model.LookAsync(default);
            world.Down("a");
            world.Down("b");
            await model.LookAsync(default);
            Assert.Equal("offline", Assert.Single(host.Conditions).Key);
            Assert.Empty(host.Store.Events);
            await model.LookAsync(default);
            Assert.Empty(host.Conditions);
        }
    }

    [AvaloniaTheory]
    [InlineData(true, "down:")]
    [InlineData(false, "offline")]
    public async Task With_one_server_the_connection_decides_whose_fault_it_is(bool connected, string key)
    {
        var (model, world, host) = Ready(connected, "a");
        using (model)
        {
            world.Down("a");
            await model.LookAsync(default);
            Assert.StartsWith(key, Assert.Single(host.Conditions).Key);
        }
    }

    [AvaloniaFact]
    public async Task A_certificate_is_said_in_time_and_taking_a_server_off_takes_its_warnings_down()
    {
        var (model, world, host) = Ready(true, "https://a", "b");
        using (model)
        {
            world.Next["a"] = new Queue<Finding>([new Finding(Trouble.None, "200", 5, DateTime.Now.AddDays(3.5))]);
            await model.LookAsync(default);
            Assert.StartsWith("certificate:", Assert.Single(host.Conditions).Key);
            Assert.Equal(3, model.Targets[0].CertificateLeft);

            model.Selected = model.Targets[0];
            model.RemoveCommand.Execute(null);
            Assert.Empty(host.Conditions);
        }
    }

    [AvaloniaFact]
    public void The_list_is_kept_and_nothing_is_scheduled_without_one()
    {
        var (empty, _, bare) = Ready();
        using (empty)
            Assert.Empty(((FakeHost.FakeBackgroundWork)bare.Background).Scheduled);

        var (model, world, host) = Ready(true, "nas:22");
        using (model)
        {
            model.NewAddress = "NAS:22";
            model.AddCommand.Execute(null);
            Assert.True(model.HasError);
            Assert.Single(model.Targets);
            model.IntervalIndex = 0;
            Assert.Equal(TimeSpan.FromMinutes(1), ((FakeHost.FakeBackgroundWork)host.Background).Scheduled[^1].Interval);
        }
        using var again = new ProwlViewModel(host, world.Check, () => true, TimeSpan.Zero);
        Assert.Equal("nas:22", Assert.Single(again.Targets).Address);
        Assert.Equal(0, again.IntervalIndex);
    }

    /// <summary>Answers each connection on this machine with one line, with or without a certificate.</summary>
    private static async Task<Finding> Ask(string status, X509Certificate2? certificate = null, bool own = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                Stream stream = client.GetStream();
                if (certificate is not null)
                {
                    var secure = new SslStream(stream);
                    await secure.AuthenticateAsServerAsync(certificate);
                    stream = secure;
                }
                await stream.ReadAtLeastAsync(new byte[4096], 16);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nLocation: /login\r\nConnection: close\r\n\r\n"));
                await stream.FlushAsync();
            }
            catch (Exception)
            {
                // A caller that does not like the certificate hangs up.
            }
        });
        var found = await Prober.CheckAsync(Address.Parse($"{(certificate is null ? "http" : "https")}://127.0.0.1:{port}/")!, own, default);
        await serving;
        return found;
    }

    [Theory]
    [InlineData("200 OK", Trouble.None)]
    [InlineData("302 Found", Trouble.None)]
    [InlineData("401 Unauthorized", Trouble.None)]
    [InlineData("404 Not Found", Trouble.BadAnswer)]
    [InlineData("503 Service Unavailable", Trouble.BadAnswer)]
    public async Task A_login_or_a_detour_is_an_answer_and_an_error_is_not(string status, Trouble trouble)
    {
        var found = await Ask(status);
        Assert.Equal((trouble, status[..3]), (found.Trouble, found.Detail));
    }

    [Theory]
    [InlineData(20, false, Trouble.Certificate)]
    [InlineData(20, true, Trouble.None)]
    [InlineData(-2, true, Trouble.Certificate)]
    public async Task A_homemade_certificate_counts_only_where_it_was_said_and_only_until_it_ends(int days, bool own, Trouble trouble)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-10), DateTimeOffset.Now.AddDays(days));
        using var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);

        var found = await Ask("200 OK", certificate, own);
        Assert.Equal(trouble, found.Trouble);
        Assert.Equal(certificate.NotAfter, found.CertificateUntil!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_port_is_open_or_it_is_not()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = Address.Parse("127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port)!;
        Assert.True((await Prober.CheckAsync(address, false, default)).IsUp);
        listener.Stop();
        Assert.Equal(Trouble.NoAnswer, (await Prober.CheckAsync(address, false, default)).Trouble);
    }
}
