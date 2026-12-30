using System.Net;
using CloudDisk.Core;
using static CloudDisk.Tests.Bench;

namespace CloudDisk.Tests;

public class CodeTests
{
    [Fact]
    public void Code_supports_human_typing()
    {
        var code = AccessCode.Generate();
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", code.Text);
        Assert.Equal(code.Text, AccessCode.Parse(" " + code.Text.ToLowerInvariant().Replace("-", " "))!.Text);
        Assert.Equal("0111-0000-0000", AccessCode.Parse("oil1-0000-0000")!.Text);
        Assert.Null(AccessCode.Parse("0000-0000"));
        Assert.Null(AccessCode.Parse("0000-0000-000!"));
    }

    [Fact]
    public void Proof_depends_on_both_certificates_and_role()
    {
        var code = AccessCode.Parse("0000-0000-0000")!;
        var proof = code.Proof("client", "n1", "n2", "host", "client");
        // Un intermédiaire présente un autre certificat : la preuve ne correspond plus.
        Assert.NotEqual(proof, code.Proof("client", "n1", "n2", "intermediaire", "client"));
        Assert.NotEqual(proof, code.Proof("client", "n1", "n2", "host", "intermediaire"));
        Assert.NotEqual(proof, code.Proof("host", "n1", "n2", "host", "client"));
    }
}

public class ConnectionTests
{
    [Fact]
    public async Task Valid_code_and_approval_give_access_once()
    {
        using var b = new Bench();
        var code = b.Host.Code!.Value.Text;
        AccessRequest? seen = null;
        var owner = b.Owner;
        b.Owner = (r, ct) => { seen = r; return owner(r, ct); };
        var waited = false;
        await using var pc = await b.PairAsync(onWaiting: () => waited = true);
        Assert.True(waited);
        Assert.Equal("PC de test", seen!.DeviceName);
        Assert.Equal(["Documents"], (await pc.ListAsync("/", 0)).Entries.Select(e => e.Name));
        Assert.Single(b.Host.Sessions);
        Assert.Null(b.Host.Code);
        await Fails(Err.BadCode, () => b.PairAsync(code));
    }

    [Fact]
    public async Task Wrong_expired_and_revoked_codes_are_rejected()
    {
        using var b = new Bench();
        b.Owner = (_, _) => throw new InvalidOperationException("Le propriétaire ne doit pas être sollicité.");
        var good = b.Host.Code!.Value.Text;
        var wrong = good[..^1] + (good[^1] == '0' ? '1' : '0');
        await Fails(Err.BadCode, () => b.PairAsync(wrong));
        b.Host.RevokeCode();
        await Fails(Err.BadCode, () => b.PairAsync(good));
        b.Host.NewCode(TimeSpan.Zero);
        Assert.Null(b.Host.Code);
        await Fails(Err.Expired, () => b.PairAsync("0000-0000-0000"));
        Assert.Empty(b.Config.Read(d => d.Devices.ToList()));
    }

    [Fact]
    public async Task Repeated_failures_block_even_the_right_code()
    {
        using var b = new Bench();
        var good = b.Host.Code!.Value.Text;
        var wrong = good[..^1] + (good[^1] == '0' ? '1' : '0');
        for (var i = 0; i < 5; i++) await Fails(Err.BadCode, () => b.PairAsync(wrong));
        await Fails(Err.TooMany, () => b.PairAsync(good));
    }

    [Fact]
    public async Task Refusal_gives_no_access()
    {
        using var b = new Bench();
        b.Owner = (_, _) => Task.FromResult<Dictionary<string, Rights>?>(null);
        await Fails(Err.Refused, () => b.PairAsync());
        await Fails(Err.NotAuthorized, () => Resume(b));
        Assert.Empty(b.Host.Sessions);
    }

    [Fact]
    public async Task Code_revoked_while_waiting_cancels_the_request()
    {
        using var b = new Bench();
        b.Owner = (_, _) => { b.Host.RevokeCode(); return Task.FromResult<Dictionary<string, Rights>?>([]); };
        await Fails(Err.Expired, () => b.PairAsync());
        Assert.Empty(b.Config.Read(d => d.Devices.ToList()));
    }

    [Fact]
    public async Task Client_leaving_withdraws_the_request()
    {
        using var b = new Bench();
        using var leave = new CancellationTokenSource();
        var withdrawn = new TaskCompletionSource();
        b.Owner = async (_, ct) =>
        {
            leave.Cancel();
            try { await Task.Delay(Timeout.Infinite, ct); } finally { withdrawn.SetResult(); }
            return [];
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.PairAsync(ct: leave.Token));
        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(b.Config.Read(d => d.Devices.ToList()));
    }

    [Fact]
    public async Task Resume_works_without_code_until_revoked()
    {
        using var b = new Bench();
        await using (var first = await b.PairAsync()) { }
        await using var pc = await Resume(b);
        Assert.Single((await pc.ListAsync("/", 0)).Entries);

        var closed = new TaskCompletionSource();
        pc.Closed += closed.SetResult;
        b.Host.Revoke(Identity.Fingerprint(b.ClientId));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Fails(Err.Offline, () => pc.ListAsync("/", 0));
        await Fails(Err.NotAuthorized, () => Resume(b));
    }

    [Fact]
    public async Task Expired_authorization_is_refused_even_in_an_open_session()
    {
        using var b = new Bench();
        await using var pc = await b.PairAsync();
        b.Config.Update(d => d.Devices[0].AuthorizedUntil = DateTime.UtcNow.AddSeconds(-1));
        await Fails(Err.NotAuthorized, () => pc.ListAsync("/", 0));
        await Fails(Err.NotAuthorized, () => Resume(b));
    }

    [Fact]
    public async Task Another_pc_cannot_pass_for_a_known_one()
    {
        using var b = new Bench();
        using var impostor = new Bench();
        await using (var pc = await b.PairAsync()) { }
        var known = new KnownHost(Identity.Fingerprint(b.HostId), "Hôte", "127.0.0.1", impostor.Host.Port);
        b.Host.Stop();
        await Fails(Err.Impostor, () => RemotePc.ResumeAsync(b.ClientId, known, default));
    }

    [Fact]
    public async Task Stopping_the_host_closes_the_session()
    {
        using var b = new Bench();
        await using var pc = await b.PairAsync();
        var closed = new TaskCompletionSource();
        pc.Closed += closed.SetResult;
        b.Host.Stop();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => b.Host.Sessions.Count == 0);
    }

    [Fact]
    public async Task Garbage_does_not_disturb_the_host()
    {
        using var b = new Bench();
        using (var raw = new System.Net.Sockets.TcpClient())
        {
            await raw.ConnectAsync(b.Address);
            await raw.GetStream().WriteAsync(new byte[1000]);
        }
        await using var pc = await b.PairAsync();
        Assert.True(pc.IsConnected);
    }

    static Task<RemotePc> Resume(Bench b) =>
        RemotePc.ResumeAsync(b.ClientId, new KnownHost(Identity.Fingerprint(b.HostId), "Hôte", "127.0.0.1", b.Host.Port), default);
}

public class NetworkTests
{
    [Theory]
    [InlineData("192.168.1.10", true), InlineData("10.0.0.1", true), InlineData("172.16.0.1", true), InlineData("127.0.0.1", true)]
    [InlineData("172.32.0.1", false), InlineData("8.8.8.8", false), InlineData("192.169.0.1", false)]
    public void Only_private_addresses_are_local(string address, bool local) => Assert.Equal(local, Discovery.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public void Direct_cable_is_preferred_to_wifi()
    {
        IPAddress Ip(string s) => IPAddress.Parse(s);
        List<Discovery.Link> links = [new(Ip("192.168.1.58"), Ip("255.255.255.0"), true, true, 2_402_000_000), new(Ip("169.254.7.8"), Ip("255.255.0.0"), false, false, 1_000_000_000)];
        IPEndPoint wifi = new(Ip("192.168.1.200"), 47821), cable = new(Ip("169.254.99.1"), 47821), unknown = new(Ip("10.0.0.1"), 47821);
        Assert.Equal([cable, wifi, unknown], Discovery.FastestFirst([unknown, wifi, cable], links));
    }
}

/// <summary>Seul test à dépendre du port UDP partagé : il ne tourne pas en même temps que les autres.</summary>
[CollectionDefinition("UDP", DisableParallelization = true)]
public class UdpCollection;

[Collection("UDP")]
public class DiscoveryTests
{
    [Fact]
    public async Task Host_is_found_by_code_and_by_fingerprint_only()
    {
        using var b = new Bench();
        var found = await Discovery.FindAsync(AccessCode.Parse(b.Host.Code!.Value.Text)!.Locator, default);
        Assert.Contains(b.Address, found);
        Assert.Contains(b.Address, await Discovery.FindAsync(Identity.Fingerprint(b.HostId), default));
        Assert.DoesNotContain(b.Address, await Discovery.FindAsync("inconnu", default));
    }
}
