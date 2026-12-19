using System.Net;
using System.Net.Sockets;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec25;

/// <summary>Spec 25, web host rules 1-3 and acceptance criterion 10.</summary>
[Collection("ui")]
public class SecurityTests
{
    private static async Task<bool> CanConnect(IPAddress a, int port)
    {
        try { using var c = new TcpClient(a.AddressFamily); using var cts = new CancellationTokenSource(400); await c.ConnectAsync(a, port, cts.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }

    public static IEnumerable<object?[]> Refused()
    {
        const string add = """{"kind":"rest"}""";
        yield return ["GET /api/events without cookie", "GET", "/api/events", null, false, true, "same", null];
        yield return ["GET /api/items without cookie", "GET", "/api/items?q=a", null, false, true, "same", null];
        yield return ["GET /api/places without cookie", "GET", "/api/places", null, false, true, "same", null];
        yield return ["GET / without cookie", "GET", "/", null, false, true, "same", null];
        yield return ["POST queue without cookie", "POST", "/api/queue", add, false, true, "same", null];
        yield return ["POST queue without X-Frontier", "POST", "/api/queue", add, true, false, "same", null];
        yield return ["POST queue with a foreign Origin", "POST", "/api/queue", add, true, true, "http://evil.example", null];
        yield return ["POST queue with no Origin", "POST", "/api/queue", add, true, true, null, null];
        yield return ["POST queue with the Origin of another port", "POST", "/api/queue", add, true, true, "http://127.0.0.1:1", null];
        yield return ["POST queue with a foreign Host", "POST", "/api/queue", add, true, true, "same", "evil.example:80"];
        yield return ["GET items with a foreign Host", "GET", "/api/items?q=a", null, true, true, "same", "evil.example"];
        yield return ["POST auto without X-Frontier", "POST", "/api/auto", """{"on":true}""", true, false, "same", null];
        yield return ["POST auto with a foreign Origin", "POST", "/api/auto", """{"on":true}""", true, true, "https://evil.example", null];
        yield return ["POST queue/run without cookie", "POST", "/api/queue/run", "{}", false, true, "same", null];
        yield return ["POST stop with a foreign Origin", "POST", "/api/stop", "{}", true, true, "https://evil.example", null];
        yield return ["POST connect pair without X-Frontier", "POST", "/api/connect", """{"action":"pair"}""", true, false, "same", null];
        yield return ["DELETE queue entry without X-Frontier", "DELETE", "/api/queue/j1", null, true, false, "same", null];
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task P25_AC10_a_call_that_is_not_from_the_page_gets_403_and_nothing_happens(string name, string method, string path, string? body, bool cookie, bool header, string? origin, string? hostName)
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        await rig.WaitConnectedAsync();
        var seeded = await rig.AddJob("""{"kind":"home"}""");
        Assert.Equal(200, seeded.Status);
        var before = await rig.StateAsync();
        string? host = hostName is null ? null : hostName.StartsWith("evil.example:") ? "evil.example:" + rig.Port : hostName;
        var req = rig.Req(new HttpMethod(method), path, body, cookie, header, origin, host);
        var answer = await rig.Drive(rig.Http.SendAsync(req));
        Assert.True((int)answer.StatusCode == 403, name + " gave " + (int)answer.StatusCode);
        var after = await rig.StateAsync();
        Assert.Equal(before["queue"]!.AsArray().Count, after["queue"]!.AsArray().Count);
        Assert.False(after["mode"]!["auto"]!.GetValue<bool>());
        Assert.False(after["mode"]!["active"]!.GetValue<bool>());
        rig.AssertNoAct();
        rig.AssertNoControl();
    }

    [Fact]
    public async Task P25_AC10_a_wrong_key_on_the_first_call_gets_403_and_no_cookie()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        var r = await rig.Drive(rig.Http.GetAsync(rig.BaseUrl + "/?k=00"));
        Assert.Equal(403, (int)r.StatusCode);
        Assert.False(r.Headers.Contains("Set-Cookie"));
        var empty = await rig.Drive(rig.Http.GetAsync(rig.BaseUrl + "/?k="));
        Assert.Equal(403, (int)empty.StatusCode);
    }

    [Fact]
    public async Task P25_AC10_a_cookie_that_the_app_did_not_give_is_refused()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        var req = rig.Req(HttpMethod.Get, "/api/items?q=a", cookie: false);
        req.Headers.Add("Cookie", "frontier=00112233445566778899");
        Assert.Equal(403, (int)(await rig.Drive(rig.Http.SendAsync(req))).StatusCode);
    }

    [Fact]
    public async Task P25_AC10_a_call_with_cookie_header_origin_and_host_of_the_page_works_so_the_403s_are_not_a_blanket()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        Assert.Equal(200, (await rig.AddJob("""{"kind":"home"}""")).Status);
        Assert.Equal(200, (int)(await rig.Drive(rig.Http.SendAsync(rig.Req(HttpMethod.Get, "/api/items?q=a")))).StatusCode);
        Assert.Equal(200, (int)(await rig.Drive(rig.Http.SendAsync(rig.Req(HttpMethod.Get, "/api/items?q=a", host: "localhost:" + rig.Port)))).StatusCode);
    }

    [Fact]
    public async Task P25_AC10_the_port_listens_on_127_0_0_1_only_not_on_the_ipv6_loopback_and_not_on_a_lan_address()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        Assert.True(await CanConnect(IPAddress.Loopback, rig.Port));
        Assert.False(await CanConnect(IPAddress.IPv6Loopback, rig.Port), "::1");
        var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToList();
        foreach (var a in lan) Assert.False(await CanConnect(a, rig.Port), a.ToString());
    }

    [Fact]
    public async Task P25_Web1_without_port_the_app_takes_a_free_one_and_the_printed_link_names_127_0_0_1_with_a_key()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        Assert.Matches(@"Open http://127\.0\.0\.1:\d+/\?k=[0-9a-f]{20,}", rig.Out.ToString());
    }

    [Fact]
    public async Task P25_Web2_the_cookie_is_http_only_same_site_strict_and_the_key_call_redirects_to_the_page()
    {
        using var rig = new UiRig();
        rig.Start();
        string? url = null;
        await Settling.WaitFor(() => (url = rig.Out.ToString().Split('\n').FirstOrDefault(l => l.StartsWith("Open http://"))?[5..].Trim()) != null, 20);
        var r = await rig.Drive(rig.Http.GetAsync(url!));
        Assert.Equal(302, (int)r.StatusCode);
        Assert.Equal("/", r.Headers.Location?.ToString());
        var cookie = r.Headers.GetValues("Set-Cookie").First().ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
    }

    [Fact]
    public async Task P25_Web3_the_page_has_a_content_security_policy_of_its_own_origin_only_and_no_external_file()
    {
        using var rig = new UiRig();
        await rig.StartAndSignInAsync();
        var page = await rig.Drive(rig.Http.SendAsync(rig.Req(HttpMethod.Get, "/")));
        Assert.StartsWith("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").First());
        var html = await page.Content.ReadAsStringAsync();
        Assert.DoesNotMatch(@"(src|href)=""(https?:)?//", html);
        Assert.DoesNotContain("<script>", html);
    }
}
