using System.Net;
using System.Security.Cryptography.X509Certificates;
using CloudDisk.Core;

namespace CloudDisk.Tests;

/// <summary>Un hôte et un client réels, reliés en TLS sur la boucle locale.</summary>
public sealed class Bench : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("clouddisk-test-").FullName;
    public readonly Config Config;
    public readonly HostService Host;
    public readonly X509Certificate2 HostId, ClientId;
    public readonly Share Docs, Hidden;
    /// <summary>Réponse du propriétaire ; null pour refuser.</summary>
    public Func<AccessRequest, CancellationToken, Task<Dictionary<string, Rights>?>> Owner;

    public Bench(Rights rights = Rights.Read)
    {
        Config = new Config(Path.Combine(Root, "host"));
        HostId = Identity.LoadOrCreate(Path.Combine(Root, "host"));
        ClientId = Identity.LoadOrCreate(Path.Combine(Root, "client"));
        Docs = new("docs", "Documents", Directory.CreateDirectory(Path.Combine(Root, "Docs")).FullName);
        Hidden = new("hidden", "Secret", Directory.CreateDirectory(Path.Combine(Root, "Hidden")).FullName);
        File.WriteAllText(Path.Combine(Docs.Path, "a.txt"), "bonjour");
        File.WriteAllText(Path.Combine(Hidden.Path, "secret.txt"), "secret");
        Config.Update(d => d.Shares.AddRange([Docs, Hidden]));
        Owner = (_, _) => Task.FromResult<Dictionary<string, Rights>?>(new() { ["docs"] = rights, ["hidden"] = Rights.None });
        Host = new HostService(Config, HostId, new Journal(Root), (r, ct) => Owner(r, ct));
        Host.Start(IPAddress.Loopback);
        Host.NewCode();
    }

    public IPEndPoint Address => new(IPAddress.Loopback, Host.Port);

    public Task<RemotePc> PairAsync(string? code = null, Action? onWaiting = null, CancellationToken ct = default) =>
        RemotePc.PairAsync(ClientId, "PC de test", AccessCode.Parse(code ?? Host.Code!.Value.Text)!, Address, onWaiting ?? (() => { }), ct);

    public static async Task Fails(string expected, Func<Task> action) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<CloudDiskException>(action)).Code);

    public static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    public void Dispose()
    {
        Host.Stop();
        HostId.Dispose();
        ClientId.Dispose();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
