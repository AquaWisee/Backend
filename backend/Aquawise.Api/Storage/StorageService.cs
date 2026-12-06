using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Aquawise.Api.Auth;
using Microsoft.AspNetCore.StaticFiles;

namespace Aquawise.Api.Storage;

/// <summary>
/// Private object storage for work order photos and report files (PRD §6.1). Only the
/// backend writes; clients get short-lived signed URLs (signed_url_ttl_s, 1 hour).
/// </summary>
public interface IStorageService
{
    string Provider { get; }
    Task PutAsync(string path, byte[] content, string contentType, CancellationToken ct);
    Task DeleteAsync(IReadOnlyCollection<string> paths, CancellationToken ct);
    /// <summary>path → signed URL. Paths that could not be signed are left out.</summary>
    Task<IReadOnlyDictionary<string, string>> SignAsync(IReadOnlyCollection<string> paths, TimeSpan ttl, CancellationToken ct);
}

public sealed class SupabaseOptions
{
    public string? Url { get; set; }
    /// <summary>service_role key: server only, never sent to a client. Keep it in user secrets or the .env file.</summary>
    public string? ServiceRoleKey { get; set; }
    public string Bucket { get; set; } = "aquawise";

    public bool Configured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ServiceRoleKey);
}

/// <summary>Supabase Storage REST API on a private bucket.</summary>
public sealed class SupabaseStorage(HttpClient http, SupabaseOptions options) : IStorageService
{
    public string Provider => "supabase";

    public static void Configure(HttpClient http, SupabaseOptions o)
    {
        http.BaseAddress = new Uri(o.Url!.TrimEnd('/') + "/storage/v1/");
        http.DefaultRequestHeaders.Add("apikey", o.ServiceRoleKey);
        http.DefaultRequestHeaders.Authorization = new("Bearer", o.ServiceRoleKey);
    }

    public async Task PutAsync(string path, byte[] content, string contentType, CancellationToken ct)
    {
        using var body = new ByteArrayContent(content);
        body.Headers.ContentType = new(contentType);
        using var res = await http.PostAsync($"object/{options.Bucket}/{Escape(path)}", body, ct);
        await EnsureAsync(res, "upload", ct);
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return;
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"object/{options.Bucket}")
        {
            Content = JsonContent.Create(new { prefixes = paths }),
        };
        using var res = await http.SendAsync(req, ct);
        await EnsureAsync(res, "delete", ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> SignAsync(IReadOnlyCollection<string> paths, TimeSpan ttl,
        CancellationToken ct)
    {
        if (paths.Count == 0) return new Dictionary<string, string>();
        using var res = await http.PostAsJsonAsync($"object/sign/{options.Bucket}",
            new { expiresIn = (int)ttl.TotalSeconds, paths }, ct);
        await EnsureAsync(res, "sign", ct);
        var signed = await res.Content.ReadFromJsonAsync<List<SignedPath>>(ct) ?? [];
        var root = http.BaseAddress!.ToString().TrimEnd('/');
        return signed.Where(s => s.Error is null && s.SignedUrl is not null && s.Path is not null)
            .ToDictionary(s => s.Path!, s => root + s.SignedUrl);
    }

    private sealed record SignedPath(string? Path, [property: JsonPropertyName("signedURL")] string? SignedUrl, string? Error);

    private static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static async Task EnsureAsync(HttpResponseMessage res, string what, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException($"Supabase Storage {what} failed: {(int)res.StatusCode} {body}");
    }
}

/// <summary>
/// Laptop/offline fallback (PRD §6.9): files under Storage:LocalPath, served by
/// GET /api/files/{path}?exp=&amp;sig= with an HMAC signature that expires like a Supabase URL.
/// </summary>
public sealed class LocalDiskStorage(string root, JwtOptions jwt, IHttpContextAccessor http) : IStorageService
{
    public string Provider => "local";

    public async Task PutAsync(string path, byte[] content, string contentType, CancellationToken ct)
    {
        var full = FullPath(path) ?? throw new ArgumentException("Bad storage path.", nameof(path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllBytesAsync(full, content, ct);
    }

    public Task DeleteAsync(IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        foreach (var p in paths)
            if (FullPath(p) is { } full && File.Exists(full)) File.Delete(full);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> SignAsync(IReadOnlyCollection<string> paths, TimeSpan ttl,
        CancellationToken ct)
    {
        var exp = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds();
        var req = http.HttpContext?.Request;
        var origin = req is null ? "" : $"{req.Scheme}://{req.Host}";
        IReadOnlyDictionary<string, string> urls = paths.Distinct().ToDictionary(p => p,
            p => $"{origin}/api/files/{p}?exp={exp}&sig={Signature(p, exp)}");
        return Task.FromResult(urls);
    }

    /// <summary>The file for a signed request, or null when the signature is wrong or expired.</summary>
    public string? Resolve(string path, long exp, string? sig)
    {
        if (exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds() || sig is null) return null;
        var expected = Encoding.ASCII.GetBytes(Signature(path, exp));
        if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(sig))) return null;
        return FullPath(path) is { } full && File.Exists(full) ? full : null;
    }

    private string Signature(string path, long exp) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("files:" + jwt.SigningKey),
            Encoding.UTF8.GetBytes($"{path}\n{exp}")));

    // Keeps every path inside the root (no "..").
    private string? FullPath(string path)
    {
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, path));
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }
}

public static class StorageSetup
{
    public static void AddStorage(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var supabase = config.GetSection("Supabase").Get<SupabaseOptions>() ?? new SupabaseOptions();
        services.AddSingleton(supabase);
        if (supabase.Configured)
        {
            services.AddHttpClient<IStorageService, SupabaseStorage>(http => SupabaseStorage.Configure(http, supabase));
            return;
        }
        var root = config["Storage:LocalPath"] is { Length: > 0 } p ? p : Path.Combine(env.ContentRootPath, "App_Data", "storage");
        services.AddSingleton(sp => new LocalDiskStorage(root, sp.GetRequiredService<JwtOptions>(),
            sp.GetRequiredService<IHttpContextAccessor>()));
        services.AddSingleton<IStorageService>(sp => sp.GetRequiredService<LocalDiskStorage>());
    }

    /// <summary>GET /api/files/{path}: serves local-disk files to holders of a signed URL (no login: the URL is the key).</summary>
    public static void MapLocalFiles(this RouteGroupBuilder api)
    {
        var types = new FileExtensionContentTypeProvider();
        api.MapGet("/files/{**path}", (string path, long exp, string? sig, IServiceProvider sp) =>
        {
            if (sp.GetService<LocalDiskStorage>()?.Resolve(path, exp, sig) is not { } full) return Results.NotFound();
            return Results.File(full, types.TryGetContentType(full, out var ct) ? ct : "application/octet-stream",
                Path.GetFileName(full));
        }).AllowAnonymous().ExcludeFromDescription();
    }
}
