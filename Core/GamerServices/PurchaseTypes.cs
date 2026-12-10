namespace Microsoft.Xna.Framework.GamerServices
{
    /// <summary>The store a product id is mapped to.</summary>
    public enum StorePlatform { Apple, Google, Steam, Epic }

    /// <summary>
    /// A product the game sells, by logical id (for example <c>cardback.flag.au</c>, <c>theme.table.velvetnoir</c>, <c>removeads</c>),
    /// with each store's own id for it.
    /// </summary>
    public sealed record ProductDefinition(string Id, IReadOnlyDictionary<StorePlatform, string> StoreIds);

    /// <summary>A product as a store reports it. The game shows <see cref="FormattedPrice"/> and never hard-codes a price.</summary>
    public sealed record StoreProduct(string Id, string Title, string FormattedPrice, string CurrencyCode, bool Owned);

    /// <summary>Result of a purchase attempt.</summary>
    public enum PurchaseStatus { Purchased, AlreadyOwned, Cancelled, Pending, Failed }
}
