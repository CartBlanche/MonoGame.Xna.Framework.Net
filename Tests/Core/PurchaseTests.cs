using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.GamerServices;
using NUnit.Framework;

namespace Microsoft.Xna.Framework.Net.Tests
{
    [TestFixture]
    public class PurchaseTests
    {
        private IPurchaseProvider originalLive;
        private IPurchaseProvider originalLocal;

        [SetUp]
        public void SetUp()
        {
            originalLive = PurchaseService.LiveProvider;
            originalLocal = PurchaseService.LocalProvider;
            PurchaseService.LiveProvider = null;
            PurchaseService.LocalProvider = new LocalPurchaseProvider();
            ProductCatalog.Clear();
            ProductCatalog.Register("removeads", (StorePlatform.Google, "remove_ads"), (StorePlatform.Steam, "1001"));
            ProductCatalog.Register("theme.table.velvetnoir");
            SignedInGamer.Current.SetSignedInToLive(false);
        }

        [TearDown]
        public void TearDown()
        {
            PurchaseService.LiveProvider = originalLive;
            PurchaseService.LocalProvider = originalLocal;
            ProductCatalog.Clear();
            SignedInGamer.Current.SetSignedInToLive(false);
        }

        [Test]
        public void Catalog_MapsLogicalIdsToStoreIdsBothWays()
        {
            Assert.That(ProductCatalog.GetStoreId("removeads", StorePlatform.Google), Is.EqualTo("remove_ads"));
            Assert.That(ProductCatalog.GetStoreId("removeads", StorePlatform.Apple), Is.Null);
            Assert.That(ProductCatalog.GetProductId("1001", StorePlatform.Steam), Is.EqualTo("removeads"));
            Assert.That(ProductCatalog.GetStoreId("unknown", StorePlatform.Steam), Is.Null);
        }

        [Test]
        public async Task Local_PurchaseFailsWithoutGrantOnPurchase()
        {
            var status = await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "removeads");
            Assert.That(status, Is.EqualTo(PurchaseStatus.Failed));
            Assert.That(await PurchaseService.Provider.GetOwnedAsync(SignedInGamer.Current), Is.Empty);
        }

        [Test]
        public async Task Local_GrantOnPurchase_OwnsThenReportsAlreadyOwned()
        {
            ((LocalPurchaseProvider)PurchaseService.LocalProvider).GrantOnPurchase = true;

            Assert.That(await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "removeads"), Is.EqualTo(PurchaseStatus.Purchased));
            Assert.That(await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "removeads"), Is.EqualTo(PurchaseStatus.AlreadyOwned));
            Assert.That(await PurchaseService.Provider.GetOwnedAsync(SignedInGamer.Current), Is.EqualTo(new[] { "removeads" }));
        }

        [Test]
        public async Task Local_UnknownProductFails()
        {
            ((LocalPurchaseProvider)PurchaseService.LocalProvider).GrantOnPurchase = true;
            Assert.That(await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "nope"), Is.EqualTo(PurchaseStatus.Failed));
        }

        [Test]
        public async Task Local_GetProducts_ReportsOwnershipForKnownIdsOnly()
        {
            ((LocalPurchaseProvider)PurchaseService.LocalProvider).Grant(SignedInGamer.Current, "removeads");

            var products = await PurchaseService.Provider.GetProductsAsync(new[] { "removeads", "theme.table.velvetnoir", "nope" });

            Assert.That(products.Select(p => p.Id), Is.EqualTo(new[] { "removeads", "theme.table.velvetnoir" }));
            Assert.That(products.Single(p => p.Id == "removeads").Owned, Is.True);
            Assert.That(products.Single(p => p.Id == "theme.table.velvetnoir").Owned, Is.False);
        }

        [Test]
        public void Persistent_OwnershipSurvivesANewProviderInstance()
        {
            var path = Path.Combine(Path.GetTempPath(), "purchase-tests-" + Guid.NewGuid().ToString("N"), "purchases.json");
            try
            {
                Assert.That(new LocalPurchaseProvider(path).Grant(SignedInGamer.Current, "removeads"), Is.True);

                var reloaded = new LocalPurchaseProvider(path);
                Assert.That(reloaded.GetOwnedAsync(SignedInGamer.Current).Result, Is.EqualTo(new[] { "removeads" }));
                Assert.That(reloaded.Grant(SignedInGamer.Current, "removeads"), Is.False);
            }
            finally
            {
                var dir = Path.GetDirectoryName(path);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        [Test]
        public void Persistent_DamagedFileMeansOwnsNothing()
        {
            var dir = Path.Combine(Path.GetTempPath(), "purchase-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "purchases.json");
            try
            {
                File.WriteAllText(path, "{ not json");
                Assert.That(new LocalPurchaseProvider(path).GetOwnedAsync(SignedInGamer.Current).Result, Is.Empty);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public async Task Service_RoutesToLiveProviderOnlyWhenSignedInToLive()
        {
            var live = new FakeProvider();
            PurchaseService.LiveProvider = live;
            Assert.That(PurchaseService.IsStoreAvailable, Is.True);

            await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "removeads");
            Assert.That(live.Purchases, Is.Zero);

            SignedInGamer.Current.SetSignedInToLive(true);
            await PurchaseService.Provider.PurchaseAsync(SignedInGamer.Current, "removeads");
            Assert.That(live.Purchases, Is.EqualTo(1));
        }

        [Test]
        public void Service_StoreIsUnavailableWithoutLiveProvider()
        {
            Assert.That(PurchaseService.IsStoreAvailable, Is.False);
        }

        [Test]
        public void Service_ForwardsOwnershipChangedFromLiveProvider()
        {
            var live = new FakeProvider();
            PurchaseService.LiveProvider = live;
            var raised = 0;
            PurchaseService.Provider.OwnershipChanged += (_, _) => raised++;

            live.Raise();

            Assert.That(raised, Is.EqualTo(1));
        }

        private sealed class FakeProvider : IPurchaseProvider
        {
            public int Purchases;
            public event EventHandler OwnershipChanged;
            public void Raise() => OwnershipChanged?.Invoke(this, EventArgs.Empty);

            public Task<System.Collections.Generic.IReadOnlyList<StoreProduct>> GetProductsAsync(System.Collections.Generic.IEnumerable<string> ids, System.Threading.CancellationToken ct = default)
                => Task.FromResult<System.Collections.Generic.IReadOnlyList<StoreProduct>>(Array.Empty<StoreProduct>());

            public Task<PurchaseStatus> PurchaseAsync(SignedInGamer gamer, string id, System.Threading.CancellationToken ct = default)
            {
                Purchases++;
                return Task.FromResult(PurchaseStatus.Purchased);
            }

            public Task<System.Collections.Generic.IReadOnlyList<string>> GetOwnedAsync(SignedInGamer gamer, System.Threading.CancellationToken ct = default)
                => Task.FromResult<System.Collections.Generic.IReadOnlyList<string>>(Array.Empty<string>());
        }
    }
}
