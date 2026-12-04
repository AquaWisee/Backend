using System.Text.Json;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Aquawise.Api.Common;

/// <summary>
/// Reads system_settings (PRD §4.1) with a short cache, so authorised users can
/// tune behaviour without a deploy and ingestion doesn't query settings per message.
/// </summary>
public sealed class SettingsService(IServiceScopeFactory scopes, IMemoryCache cache)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private const string CacheKey = "system_settings";

    public async Task<IReadOnlyDictionary<string, JsonElement>> AllAsync(CancellationToken ct = default)
    {
        if (cache.TryGetValue(CacheKey, out IReadOnlyDictionary<string, JsonElement>? hit) && hit is not null)
            return hit;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AquawiseDbContext>();
        var rows = await db.SystemSettings.AsNoTracking().ToListAsync(ct);
        var map = rows.ToDictionary(r => r.Key, r => JsonDocument.Parse(r.Value).RootElement.Clone());
        cache.Set(CacheKey, (IReadOnlyDictionary<string, JsonElement>)map, Ttl);
        return map;
    }

    public void Invalidate() => cache.Remove(CacheKey);

    public static decimal Number(IReadOnlyDictionary<string, JsonElement> s, string key, decimal fallback) =>
        s.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : fallback;

    public static decimal Number(IReadOnlyDictionary<string, JsonElement> s, string key, string prop, decimal fallback) =>
        s.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Object &&
        v.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetDecimal()
            : fallback;
}
