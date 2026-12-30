using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using CloudDisk.Core;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

public sealed class UpdateTests : IDisposable
{
    readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly byte[] _installer = RandomNumberGenerator.GetBytes(300_000);
    readonly Dictionary<string, byte[]> _site = [];
    readonly HttpListener _server = new();
    readonly string _url, _folder = Directory.CreateTempSubdirectory("clouddisk-maj-").FullName;

    public UpdateTests()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        _server.Prefixes.Add(_url + "/");
        _server.Start();
        _ = ServeAsync();
        Publish("2.0.0");
    }

    async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var context = await _server.GetContextAsync();
                if (_site.TryGetValue(context.Request.Url!.AbsolutePath, out var body)) await context.Response.OutputStream.WriteAsync(body);
                else context.Response.StatusCode = 404;
                context.Response.Close();
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
    }

    void Publish(string version, string file = "CloudDisk.exe", ECDsa? key = null)
    {
        var text = new Release(version, file, _installer.Length, Convert.ToHexString(SHA256.HashData(_installer))).Sign(key ?? _key);
        _site["/latest/download/" + Release.FileName] = System.Text.Encoding.UTF8.GetBytes(text);
        _site[$"/download/v{version}/{file}"] = _installer;
    }

    Updater Updater(string current = "1.0.0") => new(_url, _key.ExportSubjectPublicKeyInfo(), new Version(current));

    [Fact]
    public async Task Newer_signed_version_is_downloaded_and_locked()
    {
        var release = await Updater().CheckAsync();
        Assert.Equal("2.0.0", release!.Version);
        (long, long) last = default;
        using var file = await Updater().DownloadAsync(release, _folder, (d, t) => last = (d, t));
        Assert.Equal((300_000L, 300_000L), last);
        Assert.Throws<IOException>(() => File.WriteAllText(file.Name, "remplacé"));
        Assert.Equal(_installer, File.ReadAllBytes(file.Name));
    }

    [Theory]
    [InlineData("2.0.0"), InlineData("2.0.0.0"), InlineData("2.1.0")]
    public async Task Same_or_older_version_is_ignored(string current)
    {
        // « 2.0.0 » est compilé en « 2.0.0.0 » : la même version ne doit pas être proposée en boucle.
        Assert.Null(await Updater(current).CheckAsync());
    }

    [Fact]
    public async Task Forged_descriptions_are_rejected()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Publish("9.0.0", key: other);
        await Fails(Err.BadUpdate, () => Updater().CheckAsync());

        Publish("2.0.0");
        var path = "/latest/download/" + Release.FileName;
        _site[path] = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(_site[path]).Replace("2.0.0", "3.0.0"));
        await Fails(Err.BadUpdate, () => Updater().CheckAsync());

        Publish("9.0.0", file: "..\\ailleurs.exe");
        await Fails(Err.BadUpdate, () => Updater().CheckAsync());
        _site[path] = "<html>"u8.ToArray();
        await Fails(Err.BadUpdate, () => Updater().CheckAsync());
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(-1)]
    public async Task Altered_installer_is_rejected_and_deleted(int extra)
    {
        var release = await Updater().CheckAsync();
        var altered = extra < 0 ? _installer[..^1] : [.. _installer, .. new byte[extra]];
        altered[0] ^= 1;
        _site["/download/v2.0.0/CloudDisk.exe"] = altered;
        await Fails(Err.BadUpdate, () => Updater().DownloadAsync(release!, _folder, (_, _) => { }));
        Assert.Empty(Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Previous_installer_still_running_does_not_block_the_update()
    {
        // Même nom que le nouvel installateur, comme après un premier clic resté sans suite.
        var previous = Path.Combine(_folder, "CloudDisk.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), previous);
        using var running = Process.Start(new ProcessStartInfo(previous, "-n 60 127.0.0.1") { CreateNoWindow = true })!;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => File.Delete(previous));
            using var file = await Updater().DownloadAsync((await Updater().CheckAsync())!, _folder, (_, _) => { });
            Assert.Equal(_installer, File.ReadAllBytes(file.Name));
        }
        finally { running.Kill(); running.WaitForExit(); }

        using var next = await Updater().DownloadAsync((await Updater().CheckAsync())!, _folder, (_, _) => { });
        Assert.Equal([next.Name], Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Missing_site_is_reported()
    {
        _site.Clear();
        await Fails(Err.NoUpdateServer, () => Updater().CheckAsync());
    }

    public void Dispose()
    {
        _server.Close();
        _key.Dispose();
        Directory.Delete(_folder, true);
    }
}
