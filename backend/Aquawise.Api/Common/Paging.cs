using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Common;

/// <summary>Query string shared by every list endpoint: page, pageSize, sort, q (PRD §6.4).</summary>
public sealed record ListQuery(int? Page, int? PageSize, string? Sort, string? Q)
{
    public const int MaxPageSize = 100;

    public int SafePage => Math.Max(1, Page ?? 1);
    public int SafePageSize => Math.Clamp(PageSize ?? 25, 1, MaxPageSize);
    public string? Search => string.IsNullOrWhiteSpace(Q) ? null : Q.Trim();

    /// <summary>"name" sorts ascending, "-name" descending. Unknown keys fall back to the default.</summary>
    public IQueryable<T> ApplySort<T>(IQueryable<T> query,
        IReadOnlyDictionary<string, Expression<Func<T, object?>>> keys, string defaultKey)
    {
        var raw = string.IsNullOrWhiteSpace(Sort) ? defaultKey : Sort.Trim();
        var desc = raw.StartsWith('-');
        var key = raw.TrimStart('-', '+');
        if (!keys.TryGetValue(key, out var selector))
        {
            desc = defaultKey.StartsWith('-');
            selector = keys[defaultKey.TrimStart('-')];
        }
        return desc ? query.OrderByDescending(selector) : query.OrderBy(selector);
    }
}

public sealed record Paged<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public static class PagingExtensions
{
    public static async Task<Paged<TOut>> ToPagedAsync<TIn, TOut>(this IQueryable<TIn> query, ListQuery q,
        Expression<Func<TIn, TOut>> map, CancellationToken ct)
    {
        var total = await query.CountAsync(ct);
        var items = await query.Skip((q.SafePage - 1) * q.SafePageSize).Take(q.SafePageSize)
                               .Select(map).ToListAsync(ct);
        return new Paged<TOut>(items, q.SafePage, q.SafePageSize, total);
    }
}
