using System.Collections;

namespace OutPost2.Core.Connections;

/// <summary>
/// The connections a <b>limited</b> caller may see — a Claude app the user restricted at
/// consent to some of their connections (OP2-323).
/// <para>
/// A list rather than a flag beside one, so the fact travels with the data: the resolver
/// is handed the candidates and nothing else, and it has to word a refusal differently when
/// there may be connections it was not shown. "No connection called work. You have home"
/// is fine for the owner and wrong for a limited app, because it is the same sentence for
/// a connection that does not exist and one that does — which is right — but it tells the
/// app to look elsewhere for something it has simply not been given.
/// </para>
/// <para>
/// Losing the type (a <c>.ToList()</c> somewhere) only loses that wording. It cannot widen
/// what is reachable: the filtering happened in the store, before this list was made.
/// </para>
/// </summary>
public sealed class LimitedConnections : IReadOnlyList<Connection>
{
    private readonly List<Connection> _items;

    public LimitedConnections(IEnumerable<Connection> items) => _items = [.. items];

    public Connection this[int index] => _items[index];
    public int Count => _items.Count;
    public IEnumerator<Connection> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>True when these candidates came from a limited caller's store.</summary>
    public static bool AreLimited(IReadOnlyList<Connection> connections) => connections is LimitedConnections;

    /// <summary>What a limited app hears when it names a connection it cannot use.</summary>
    public const string NotAvailable = "That connection isn't available to this app.";

    /// <summary>
    /// The refusal, listing only what the app CAN use. Identical for a name that does not
    /// exist and one that is out of reach, so it never confirms the second.
    /// </summary>
    public static string Refusal(IReadOnlyList<Connection> canUse) =>
        canUse.Count == 0
            ? $"{NotAvailable} It can't use any of your connections for this."
            : $"{NotAvailable} It can use: {string.Join(", ", canUse.Select(c => c.Label))}.";
}

public static class ConnectionListExtensions
{
    /// <summary>
    /// <c>Where</c> that keeps a limited list limited. For the tools that narrow the
    /// candidates to one provider before resolving.
    /// </summary>
    public static IReadOnlyList<Connection> Narrow(
        this IReadOnlyList<Connection> connections, Func<Connection, bool> keep) =>
        connections is LimitedConnections
            ? new LimitedConnections(connections.Where(keep))
            : connections.Where(keep).ToList();
}
