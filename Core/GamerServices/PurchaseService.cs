using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Xna.Framework.GamerServices
{
    /// <summary>
    /// Contract for purchase backends (Steam, Google Play, Apple, Epic). All products are non-consumable.
    /// </summary>
    public interface IPurchaseProvider
    {
        /// <summary>Gets the store's title, localised price and ownership for each logical product id.</summary>
        Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);

        /// <summary>Starts a purchase of one logical product id.</summary>
        Task<PurchaseStatus> PurchaseAsync(SignedInGamer gamer, string id, CancellationToken cancellationToken = default);

        /// <summary>Gets the logical ids the gamer owns. Also serves "Restore purchases".</summary>
        Task<IReadOnlyList<string>> GetOwnedAsync(SignedInGamer gamer, CancellationToken cancellationToken = default);

        /// <summary>Raised on a late approval, a refund, or a purchase made on another device.</summary>
        event EventHandler? OwnershipChanged;
    }

    /// <summary>
    /// Global purchase provider hook used by the game, following <see cref="AchievementService"/>:
    /// a live store provider when the gamer is signed in, and a persistent local provider otherwise.
    /// </summary>
    public static class PurchaseService
    {
        private static IPurchaseProvider? liveProvider;
        private static IPurchaseProvider localProvider = new LocalPurchaseProvider();
        private static readonly RoutingProvider routing = new();

        /// <summary>Gets or sets the store provider registered by a platform package's bootstrap.</summary>
        public static IPurchaseProvider? LiveProvider
        {
            get => liveProvider;
            set
            {
                if (liveProvider != null) liveProvider.OwnershipChanged -= routing.Forward;
                liveProvider = value;
                if (liveProvider != null) liveProvider.OwnershipChanged += routing.Forward;
            }
        }

        /// <summary>Gets or sets the local provider used when there is no store or the gamer is not signed in.</summary>
        public static IPurchaseProvider LocalProvider
        {
            get => localProvider;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                localProvider.OwnershipChanged -= routing.Forward;
                localProvider = value;
                localProvider.OwnershipChanged += routing.Forward;
            }
        }

        /// <summary>
        /// The provider games call: routes to the live provider for a gamer signed in to a store, otherwise to the local one.
        /// </summary>
        public static IPurchaseProvider Provider => routing;

        /// <summary>
        /// True when a store is registered. Games hide their store UI when it is false (itch.io and direct builds).
        /// </summary>
        public static bool IsStoreAvailable => LiveProvider != null;

        /// <summary>Stores the local ownership file under this game's folder instead of the shared default.</summary>
        public static void UsePersistentLocalStorage(string gameName)
        {
            if (string.IsNullOrWhiteSpace(gameName))
                throw new ArgumentException("Game name cannot be empty.", nameof(gameName));

            LocalProvider = LocalPurchaseProvider.CreateForGame(gameName.Trim());
        }

        internal static IPurchaseProvider Resolve(SignedInGamer? gamer) =>
            gamer != null && gamer.IsSignedInToLive && LiveProvider != null ? LiveProvider : LocalProvider;

        private sealed class RoutingProvider : IPurchaseProvider
        {
            public event EventHandler? OwnershipChanged;

            internal void Forward(object? sender, EventArgs e) => OwnershipChanged?.Invoke(this, e);

            public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
                => Resolve(SignedInGamer.Current).GetProductsAsync(ids, cancellationToken);

            public Task<PurchaseStatus> PurchaseAsync(SignedInGamer gamer, string id, CancellationToken cancellationToken = default)
                => Resolve(gamer).PurchaseAsync(gamer, id, cancellationToken);

            public Task<IReadOnlyList<string>> GetOwnedAsync(SignedInGamer gamer, CancellationToken cancellationToken = default)
                => Resolve(gamer).GetOwnedAsync(gamer, cancellationToken);
        }
    }

    internal sealed class PurchaseStorageModel
    {
        public Dictionary<string, List<string>> Owned { get; set; } = new(StringComparer.Ordinal);
    }

    [JsonSerializable(typeof(PurchaseStorageModel))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    internal sealed partial class PurchaseStorageJson : JsonSerializerContext
    {
    }

    /// <summary>
    /// Offline ownership kept in a JSON file. It cannot take payment: <see cref="PurchaseAsync"/> fails unless
    /// <see cref="GrantOnPurchase"/> is set, which is for development and tests. <see cref="Grant"/> records a purchase
    /// verified elsewhere (for example a live provider's receipt) so ownership survives offline.
    /// </summary>
    public sealed class LocalPurchaseProvider : IPurchaseProvider
    {
        private readonly object gate = new();
        private readonly string? storagePath;
        private bool isLoaded;
        private Dictionary<string, HashSet<string>> owned = new(StringComparer.Ordinal);

        /// <summary>When true, a purchase succeeds without payment. Development and tests only.</summary>
        public bool GrantOnPurchase { get; set; }

        public event EventHandler? OwnershipChanged;

        /// <summary>A provider kept in memory only.</summary>
        public LocalPurchaseProvider() { }

        /// <summary>A provider persisted to <paramref name="storagePath"/>.</summary>
        public LocalPurchaseProvider(string storagePath)
        {
            if (string.IsNullOrWhiteSpace(storagePath))
                throw new ArgumentException("Storage path cannot be empty.", nameof(storagePath));
            this.storagePath = storagePath;
        }

        internal static LocalPurchaseProvider CreateForGame(string gameName) => new(GetDefaultStoragePath(gameName));

        private static string GetDefaultStoragePath(string appFolderName)
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
                root = AppContext.BaseDirectory;

            if (OperatingSystem.IsAndroid())
                root = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            else if (OperatingSystem.IsIOS())
                root = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            return Path.Combine(root, appFolderName, "purchases.json");
        }

        /// <summary>Records ownership of a product. Returns false when it was already owned.</summary>
        public bool Grant(SignedInGamer gamer, string id)
        {
            ArgumentNullException.ThrowIfNull(gamer);
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Product id cannot be empty.", nameof(id));

            lock (gate)
            {
                EnsureLoaded();
                if (!owned.TryGetValue(gamer.Gamertag, out var set))
                    owned[gamer.Gamertag] = set = new HashSet<string>(StringComparer.Ordinal);
                if (!set.Add(id))
                    return false;
                Save();
            }

            OwnershipChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(ids);
            cancellationToken.ThrowIfCancellationRequested();

            var gamer = SignedInGamer.Current;
            var result = new List<StoreProduct>();
            lock (gate)
            {
                EnsureLoaded();
                owned.TryGetValue(gamer.Gamertag, out var set);
                foreach (var id in ids)
                {
                    if (!ProductCatalog.Contains(id)) continue;
                    // No store here, so no localised title or price.
                    result.Add(new StoreProduct(id, id, string.Empty, string.Empty, set != null && set.Contains(id)));
                }
            }

            return Task.FromResult<IReadOnlyList<StoreProduct>>(result);
        }

        public Task<PurchaseStatus> PurchaseAsync(SignedInGamer gamer, string id, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(gamer);
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Product id cannot be empty.", nameof(id));
            cancellationToken.ThrowIfCancellationRequested();

            if (!ProductCatalog.Contains(id))
                return Task.FromResult(PurchaseStatus.Failed);

            lock (gate)
            {
                EnsureLoaded();
                if (owned.TryGetValue(gamer.Gamertag, out var set) && set.Contains(id))
                    return Task.FromResult(PurchaseStatus.AlreadyOwned);
            }

            if (!GrantOnPurchase)
                return Task.FromResult(PurchaseStatus.Failed);

            Grant(gamer, id);
            return Task.FromResult(PurchaseStatus.Purchased);
        }

        public Task<IReadOnlyList<string>> GetOwnedAsync(SignedInGamer gamer, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(gamer);
            cancellationToken.ThrowIfCancellationRequested();

            lock (gate)
            {
                EnsureLoaded();
                IReadOnlyList<string> list = owned.TryGetValue(gamer.Gamertag, out var set)
                    ? set.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                    : Array.Empty<string>();
                return Task.FromResult(list);
            }
        }

        private void EnsureLoaded()
        {
            if (isLoaded) return;
            isLoaded = true;

            if (storagePath == null || !File.Exists(storagePath)) return;

            try
            {
                var json = File.ReadAllText(storagePath);
                if (string.IsNullOrWhiteSpace(json)) return;

                var model = JsonSerializer.Deserialize(json, PurchaseStorageJson.Default.PurchaseStorageModel);
                if (model?.Owned == null) return;

                owned = model.Owned.ToDictionary(
                    kv => kv.Key,
                    kv => new HashSet<string>(kv.Value, StringComparer.Ordinal),
                    StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // A damaged or unreadable file means "owns nothing locally"; a live provider restores real ownership.
                owned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            }
        }

        private void Save()
        {
            if (storagePath == null) return;

            try
            {
                var directory = Path.GetDirectoryName(storagePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var model = new PurchaseStorageModel
                {
                    Owned = owned.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(s => s, StringComparer.Ordinal).ToList(), StringComparer.Ordinal)
                };
                var tmp = storagePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(model, PurchaseStorageJson.Default.PurchaseStorageModel));
                File.Move(tmp, storagePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ownership stays valid in memory for this session.
            }
        }
    }
}
