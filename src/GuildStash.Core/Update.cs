using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace GuildStash.Core;

/// <summary>Single source of truth for product identity and where releases are published.</summary>
public static class AppInfo
{
    public const string Name = "Guild Stash Manager";
    public const string Author = "HelpersOfExile";
    /// <summary>GitHub "owner/name" that hosts the releases. Override per install with GuildSettings.UpdateRepo.</summary>
    public const string UpdateRepo = "nextmind-dev/GuildStashManager";
    public const string ExeAsset = "GuildStash.exe";
    public const string HashAsset = "GuildStash.exe.sha256";
}

public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string Notes, string ExeUrl, string? HashUrl, long Size);

public enum UpdateStatus { UpToDate, Available, NotPublished, Failed }
public sealed record UpdateCheck(UpdateStatus Status, UpdateInfo? Info = null, string? Error = null);

/// <summary>
/// Checks GitHub Releases and installs a newer single-file EXE. Only HTTPS to github.com / githubusercontent.com is used,
/// nothing about the user or the guild is sent, and a download is installed only if its SHA-256 matches the published
/// <c>GuildStash.exe.sha256</c> (this protects against corrupt downloads; it is not a code signature).
/// </summary>
public sealed class UpdateService(HttpClient http, string repo)
{
    public static HttpClient CreateClient(Version current)
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GuildStashManager", current.ToString(3)));   // generic client name only
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    public static bool IsTrustedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host == "github.com" || u.Host == "api.github.com" || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    public static bool TryParseVersion(string tag, out Version v) => Version.TryParse(tag.Trim().TrimStart('v', 'V'), out v!);

    public async Task<UpdateCheck> CheckAsync(Version current, CancellationToken ct = default)
    {
        try
        {
            using var resp = await http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return new(UpdateStatus.NotPublished);
            resp.EnsureSuccessStatusCode();
            var info = ParseRelease(await resp.Content.ReadAsStringAsync(ct));
            if (info == null) return new(UpdateStatus.Failed, null, "Unrecognised release format.");
            return info.Version > current ? new(UpdateStatus.Available, info) : new(UpdateStatus.UpToDate, info);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return new(UpdateStatus.Failed, null, ex.Message); }
    }

    public static UpdateInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
        if (!r.TryGetProperty("tag_name", out var tagEl) || tagEl.GetString() is not { } tag || !TryParseVersion(tag, out var ver)) return null;
        string? exe = null, hash = null; long size = 0;
        if (r.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString(); var url = a.GetProperty("browser_download_url").GetString();
                if (name == null || url == null || !IsTrustedUrl(url)) continue;
                if (name.Equals(AppInfo.ExeAsset, StringComparison.OrdinalIgnoreCase)) { exe = url; size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0; }
                else if (name.Equals(AppInfo.HashAsset, StringComparison.OrdinalIgnoreCase)) hash = url;
            }
        var page = r.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
        var notes = r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        return new(ver, tag, IsTrustedUrl(page) ? page : $"https://github.com/{AppInfo.UpdateRepo}/releases", notes, exe ?? "", hash, size);
    }

    /// <summary>Downloads the new EXE next to the running one and verifies it. Returns the path of the verified file.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, string targetPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (info.ExeUrl.Length == 0 || info.HashUrl == null) throw new InvalidOperationException("The release has no verifiable installer (EXE + SHA-256 are both required).");
        if (!IsTrustedUrl(info.ExeUrl) || !IsTrustedUrl(info.HashUrl)) throw new InvalidOperationException("Untrusted download address.");
        var expected = ParseHash(await http.GetStringAsync(info.HashUrl, ct));
        using (var resp = await http.GetAsync(info.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? info.Size;
            await using var src = await resp.Content.ReadAsStreamAsync(ct); await using var dst = File.Create(targetPath);
            var buf = new byte[81920]; long done = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0) { await dst.WriteAsync(buf.AsMemory(0, n), ct); done += n; if (total > 0) progress?.Report((double)done / total); }
        }
        try { Verify(targetPath, expected, info.Version); }
        catch { File.Delete(targetPath); throw; }
        return targetPath;
    }

    /// <summary>Accepts "hex" or "hex  filename" (sha256sum format).</summary>
    public static string ParseHash(string text) => text.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";

    public static void Verify(string path, string expectedSha256, Version expectedVersion)
    {
        using (var fs = File.OpenRead(path))
        {
            var actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (expectedSha256.Length != 64 || actual != expectedSha256) throw new InvalidDataException("The downloaded file does not match its published SHA-256.");
        }
        using (var fs = File.OpenRead(path)) if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new InvalidDataException("The downloaded file is not a Windows program.");
        var fv = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
        if (Version.TryParse(fv.FileVersion, out var v) && (v.Major != expectedVersion.Major || v.Minor != expectedVersion.Minor || v.Build != Math.Max(expectedVersion.Build, 0)))
            throw new InvalidDataException("The downloaded file has a different version than announced.");
    }

    /// <summary>Swaps the running EXE for the new one: a running Windows EXE can be renamed, not overwritten. Rolls back on failure.</summary>
    public static void Install(string currentExe, string newExe)
    {
        var old = currentExe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(currentExe, old);
        try { File.Move(newExe, currentExe); }
        catch { File.Move(old, currentExe); throw; }
    }

    public static void CleanupOld(string currentExe) { try { var old = currentExe + ".old"; if (File.Exists(old)) File.Delete(old); } catch { /* still locked by the previous process: next start */ } }
}
