using System.Net;
using System.Security.Cryptography;
using System.Text;
using GuildStash.Core;
using Xunit;

namespace GuildStash.Tests;

[Collection("Loc")]   // Loc.Lang is process-wide state
public class LocTests
{
    [Fact]
    public void English_table_keeps_placeholders_of_the_polish_source()
    {
        foreach (var (pl, en) in Loc.EnglishTable)
        {
            var a = System.Text.RegularExpressions.Regex.Matches(pl, @"\{\d+").Select(m => m.Value).OrderBy(x => x);
            var b = System.Text.RegularExpressions.Regex.Matches(en, @"\{\d+").Select(m => m.Value).OrderBy(x => x);
            Assert.True(a.SequenceEqual(b), $"placeholder mismatch: {pl}");
            Assert.NotEmpty(en);
        }
    }

    [Fact]
    public void Translates_in_english_and_falls_back_to_polish()
    {
        var was = Loc.Lang;
        try
        {
            Loc.Lang = "en";
            Assert.Equal("Deposited", Loc.T("Wrzucił"));
            Assert.Equal("Version 1.2.3", Loc.F("Wersja {0}", "1.2.3"));
            Assert.Equal("niezałożony tekst", Loc.T("niezałożony tekst"));       // unknown key -> source text
            Loc.Lang = "pl";
            Assert.Equal("Wrzucił", Loc.T("Wrzucił"));
        }
        finally { Loc.Lang = was; }
    }

    [Theory]
    [InlineData("auto", "pl", "pl")] [InlineData("auto", "en", "en")] [InlineData("auto", "de", "en")]
    [InlineData("pl", "en", "pl")] [InlineData("en", "pl", "en")] [InlineData(null, "pl", "pl")]
    public void Resolves_language(string? setting, string systemCulture, string expected) =>
        Assert.Equal(expected, Loc.Resolve(setting, new System.Globalization.CultureInfo(systemCulture)));

    [Fact]
    public void Reports_and_alerts_follow_the_language()
    {
        var was = Loc.Lang;
        try
        {
            Loc.Lang = "en";
            Assert.Contains("Operations: 0", GuildStash.Core.Analysis.ReportBuilder.Period("T", []).DiscordText);
            Assert.Contains("No flags.", GuildStash.Core.Analysis.ReportBuilder.Suspicious([], new Dictionary<string, GuildStash.Core.Storage.Review>()).DiscordText);
            Assert.Equal("No flags.", Loc.T("Brak flag."));
        }
        finally { Loc.Lang = was; }
    }

    [Theory]
    [InlineData("1152921504607303940", "1152921504607303940")]
    [InlineData("https://www.pathofexile.com/guild/profile/1152921504607303940/stash-history", "1152921504607303940")]
    [InlineData("  12345  ", "12345")]
    [InlineData("", "")]
    public void Extracts_guild_id(string input, string expected) => Assert.Equal(expected, GuildSettings.ExtractGuildId(input));

    [Fact] public void New_installs_start_without_a_guild_id() => Assert.Equal("", new GuildSettings().GuildId);
}

[Collection("Loc")]
public class UpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gs-upd-" + Guid.NewGuid().ToString("N"));
    public UpdateTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static string Release(string tag, bool withHash = true, string host = "github.com") => $$"""
        {"tag_name":"{{tag}}","html_url":"https://github.com/o/r/releases/tag/{{tag}}","body":"Notes",
         "assets":[{"name":"GuildStash.exe","size":10,"browser_download_url":"https://{{host}}/o/r/releases/download/{{tag}}/GuildStash.exe"}
                   {{(withHash ? $$""",{"name":"GuildStash.exe.sha256","size":64,"browser_download_url":"https://github.com/o/r/releases/download/{{tag}}/GuildStash.exe.sha256"}""" : "")}}]}
        """;

    private sealed class Stub(Func<string, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r.RequestUri!.ToString()));
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static HttpResponseMessage Bytes(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };

    [Theory]
    [InlineData("v1.2.3", true)] [InlineData("1.2.3", true)] [InlineData("1.2", true)] [InlineData("beta", false)]
    public void Parses_tags(string tag, bool ok) => Assert.Equal(ok, UpdateService.TryParseVersion(tag, out _));

    [Fact]
    public void Updater_only_ever_takes_the_program_files_never_data_csvs()
    {
        // data comes only from files the device owner supplies: a release that also carries CSVs must not make the updater touch them
        const string json = """
            {"tag_name":"v1.1.0","html_url":"https://github.com/x/y/releases/tag/v1.1.0","assets":[
              {"name":"guild-export.csv","browser_download_url":"https://github.com/x/y/releases/download/v1.1.0/guild-export.csv","size":10},
              {"name":"GuildStash.exe","browser_download_url":"https://github.com/x/y/releases/download/v1.1.0/GuildStash.exe","size":99},
              {"name":"GuildStash.exe.sha256","browser_download_url":"https://github.com/x/y/releases/download/v1.1.0/GuildStash.exe.sha256","size":9}]}
            """;
        var info = UpdateService.ParseRelease(json)!;
        Assert.EndsWith("/GuildStash.exe", info.ExeUrl); Assert.EndsWith("/GuildStash.exe.sha256", info.HashUrl);
        Assert.DoesNotContain(".csv", info.ExeUrl + info.HashUrl);
    }

    [Fact]
    public void Parses_release_and_rejects_untrusted_asset_hosts()
    {
        var info = UpdateService.ParseRelease(Release("v1.1.0"))!;
        Assert.Equal(new Version(1, 1, 0), info.Version); Assert.NotEmpty(info.ExeUrl); Assert.NotNull(info.HashUrl);
        var evil = UpdateService.ParseRelease(Release("v1.1.0", host: "evil.example.com"))!;
        Assert.Equal("", evil.ExeUrl);
        Assert.False(UpdateService.IsTrustedUrl("http://github.com/x"));
        Assert.True(UpdateService.IsTrustedUrl("https://objects.githubusercontent.com/x"));
    }

    [Fact]
    public async Task Check_reports_available_uptodate_and_unpublished()
    {
        UpdateService Svc(Func<string, HttpResponseMessage> f) => new(new HttpClient(new Stub(f)), "o/r");
        Assert.Equal(UpdateStatus.Available, (await Svc(_ => Ok(Release("v1.1.0"))).CheckAsync(new Version(1, 0, 0))).Status);
        Assert.Equal(UpdateStatus.UpToDate, (await Svc(_ => Ok(Release("v1.0.0"))).CheckAsync(new Version(1, 0, 0))).Status);
        Assert.Equal(UpdateStatus.NotPublished, (await Svc(_ => new HttpResponseMessage(HttpStatusCode.NotFound)).CheckAsync(new Version(1, 0, 0))).Status);
        Assert.Equal(UpdateStatus.Failed, (await Svc(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)).CheckAsync(new Version(1, 0, 0))).Status);
    }

    [Fact]
    public void Verify_rejects_wrong_hash_and_non_exe()
    {
        var f = Path.Combine(_dir, "a.exe"); File.WriteAllBytes(f, Encoding.ASCII.GetBytes("MZ-not-really"));
        var good = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant();
        Assert.Throws<InvalidDataException>(() => UpdateService.Verify(f, new string('0', 64), new Version(1, 0, 0)));
        var t = Path.Combine(_dir, "b.exe"); File.WriteAllText(t, "text");
        Assert.Throws<InvalidDataException>(() => UpdateService.Verify(t, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(t))).ToLowerInvariant(), new Version(1, 0, 0)));
        Assert.Equal(good, UpdateService.ParseHash(good + "  GuildStash.exe\n"));
    }

    [Fact]
    public async Task Download_refuses_a_file_that_does_not_match_the_published_hash_and_deletes_it()
    {
        var info = UpdateService.ParseRelease(Release("v1.1.0"))!;
        var svc = new UpdateService(new HttpClient(new Stub(u => u.EndsWith(".sha256") ? Ok(new string('a', 64)) : Bytes(Encoding.ASCII.GetBytes("MZxxxx")))), "o/r");
        var target = Path.Combine(_dir, "new.exe");
        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadAsync(info, target));
        Assert.False(File.Exists(target));
        var noHash = UpdateService.ParseRelease(Release("v1.1.0", withHash: false))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DownloadAsync(noHash, target));
    }

    [Fact]
    public async Task Download_with_matching_hash_returns_the_verified_file()
    {
        var payload = Encoding.ASCII.GetBytes("MZ-payload"); var hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var info = UpdateService.ParseRelease(Release("v1.1.0"))!;
        var svc = new UpdateService(new HttpClient(new Stub(u => u.EndsWith(".sha256") ? Ok(hash + "  GuildStash.exe") : Bytes(payload))), "o/r");
        var target = Path.Combine(_dir, "ok.exe");
        Assert.Equal(target, await svc.DownloadAsync(info, target));
        Assert.Equal(payload, File.ReadAllBytes(target));
    }

    [Fact]
    public void Install_swaps_files_keeps_old_copy_and_rolls_back_on_failure()
    {
        var cur = Path.Combine(_dir, "GuildStash.exe"); var nw = Path.Combine(_dir, "GuildStash.exe.new");
        File.WriteAllText(cur, "old"); File.WriteAllText(nw, "new");
        UpdateService.Install(cur, nw);
        Assert.Equal("new", File.ReadAllText(cur)); Assert.Equal("old", File.ReadAllText(cur + ".old")); Assert.False(File.Exists(nw));
        UpdateService.CleanupOld(cur); Assert.False(File.Exists(cur + ".old"));

        Assert.ThrowsAny<IOException>(() => UpdateService.Install(cur, Path.Combine(_dir, "missing.new")));   // new file absent -> roll back
        Assert.Equal("new", File.ReadAllText(cur));
    }
}
