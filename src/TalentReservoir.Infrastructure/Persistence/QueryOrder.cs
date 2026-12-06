using System.Linq.Expressions;
using TalentReservoir.Application.Sorting;

namespace TalentReservoir.Infrastructure.Persistence;

/// <summary>Ordering helpers for user-chosen list sorts: one direction flag instead of four LINQ methods.</summary>
public static class QueryOrder
{
    public static IOrderedQueryable<T> By<T, TKey>(this IQueryable<T> query, Expression<Func<T, TKey>> key, SortDirection direction) =>
        direction == SortDirection.Asc ? query.OrderBy(key) : query.OrderByDescending(key);

    public static IOrderedQueryable<T> ThenBy<T, TKey>(this IOrderedQueryable<T> query, Expression<Func<T, TKey>> key, SortDirection direction) =>
        direction == SortDirection.Asc ? query.ThenBy(key) : query.ThenByDescending(key);

    /// <summary>By a value that may be missing: rows without it come last in both directions.</summary>
    public static IOrderedQueryable<T> ByPresent<T, TKey>(this IQueryable<T> query, Expression<Func<T, bool>> missing, Expression<Func<T, TKey>> key, SortDirection direction) =>
        query.OrderBy(missing).ThenBy(key, direction);
}
