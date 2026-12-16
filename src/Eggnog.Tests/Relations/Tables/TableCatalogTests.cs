using System.Collections.Generic;

using Xunit;

namespace Eggnog.Relations.Tests
{

    /// <summary>
    /// Tests for <see cref="TableCatalog.RestoreFrom"/>: the catalog takes a copy's table map, and its notification
    /// list drops what was notified since and takes the copy's notifications, in place.
    /// </summary>
    public class TableCatalogTests
    {

        [Fact]
        public void RestoringTakesTheCopysMapAndNotifications()
        {
            // A copy as a database's clone builds its catalog: the same ids, its own tables.
            var catalog = new TableCatalog();
            var a = catalog.Add(new DisplacedTable());
            var b = catalog.Add(new DisplacedTable());
            var copy = new TableCatalog();
            var copiedA = new DisplacedTable();
            var copiedB = new DisplacedTable();
            Assert.Equal(a, copy.Add(copiedA));
            Assert.Equal(b, copy.Add(copiedB));
            copy.Notifications.Notify(b);
            var notifications = catalog.Notifications;

            // After the copy: a table added, and tables notified.
            var added = catalog.Add(new DisplacedTable());
            catalog.Notifications.Notify(a);
            catalog.Notifications.Notify(added);

            catalog.RestoreFrom(copy);

            Assert.Equal(2, catalog.Count);
            Assert.Same(copiedA, catalog[a]);
            Assert.Same(copiedB, catalog.GetForStaging(b));
            Assert.False(catalog.TryGetTable(added, out _));
            Assert.Throws<KeyNotFoundException>(() => catalog.GetForStaging(added));

            // The same list, holding exactly the copy's notifications; the copy's list is drained.
            Assert.Same(notifications, catalog.Notifications);
            Assert.Equal(new[] { b }, catalog.Notifications.Reset());
            Assert.True(copy.Notifications.IsEmpty);

            // The catalog adds on from the copy's map.
            Assert.Equal(added, catalog.Add(new DisplacedTable()));
            Assert.Equal(3, catalog.Count);
        }

    }

}
