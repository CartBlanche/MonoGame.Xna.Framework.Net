namespace Microsoft.Xna.Framework.GamerServices
{
    /// <summary>
    /// The products a game sells, keyed by logical id. Providers translate a logical id to their store's own id here.
    /// </summary>
    public static class ProductCatalog
    {
        private static readonly object gate = new();
        private static readonly Dictionary<string, ProductDefinition> products = new(StringComparer.Ordinal);

        /// <summary>Adds a product, or replaces one with the same id.</summary>
        public static void Register(ProductDefinition product)
        {
            ArgumentNullException.ThrowIfNull(product);
            if (string.IsNullOrWhiteSpace(product.Id))
                throw new ArgumentException("Product id cannot be empty.", nameof(product));

            lock (gate) products[product.Id] = product;
        }

        /// <summary>Registers a product with a single store id per platform.</summary>
        public static void Register(string id, params (StorePlatform Platform, string StoreId)[] storeIds)
        {
            var map = new Dictionary<StorePlatform, string>();
            foreach (var (platform, storeId) in storeIds)
                map[platform] = storeId;
            Register(new ProductDefinition(id, map));
        }

        public static bool Contains(string id)
        {
            lock (gate) return id != null && products.ContainsKey(id);
        }

        public static IReadOnlyList<ProductDefinition> All
        {
            get { lock (gate) return products.Values.ToArray(); }
        }

        /// <summary>The store's own id for a logical id, or null when the product or the mapping is unknown.</summary>
        public static string? GetStoreId(string id, StorePlatform platform)
        {
            lock (gate)
            {
                return id != null
                    && products.TryGetValue(id, out var product)
                    && product.StoreIds.TryGetValue(platform, out var storeId)
                    ? storeId : null;
            }
        }

        /// <summary>The logical id for a store's own id, or null when no product maps to it.</summary>
        public static string? GetProductId(string storeId, StorePlatform platform)
        {
            lock (gate)
            {
                foreach (var product in products.Values)
                    if (product.StoreIds.TryGetValue(platform, out var s) && string.Equals(s, storeId, StringComparison.Ordinal))
                        return product.Id;
                return null;
            }
        }

        public static void Clear()
        {
            lock (gate) products.Clear();
        }
    }
}
