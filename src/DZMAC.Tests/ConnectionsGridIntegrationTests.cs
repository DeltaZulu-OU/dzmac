using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Forms;
using BrightIdeasSoftware;
using BrightIdeasSoftware.Implementation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dzmac.Tests
{
    [TestClass]
    [DoNotParallelize]
    public class ConnectionsGridIntegrationTests
    {
        [TestMethod]
        public void Binding_GeneratesReadOnlyStatusColumnWithoutWritingModel()
        {
            RunSta(() =>
            {
                using var grid = CreateGrid();
                var first = new AdapterRow("Alpha", true);
                var second = new AdapterRow("Beta", false);
                grid.DataSource = new List<AdapterRow> { first, second };

                Assert.AreEqual(2, grid.AllColumns.Count);
                var enabled = grid.AllColumns.Single(column => column.AspectName == nameof(AdapterRow.Enabled));
                Assert.IsTrue(enabled.CheckBoxes);
                Assert.IsFalse(enabled.IsEditable);
                Assert.AreEqual(true, enabled.GetValue(first));
                Assert.AreEqual(false, enabled.GetValue(second));
                Assert.AreEqual(0, first.Writes);
                Assert.AreEqual(0, second.Writes);
            });
        }

        [TestMethod]
        public void Binding_SelectionRefreshAndEmptyTransitionPreserveModelIdentity()
        {
            RunSta(() =>
            {
                using var grid = CreateGrid();
                var first = new AdapterRow("Alpha", true);
                var second = new AdapterRow("Beta", false);
                grid.DataSource = new List<AdapterRow> { first, second };
                Assert.AreEqual(2, grid.Items.Count);
                Assert.IsNull(grid.SelectedObject);

                grid.SelectedObject = second;
                Assert.AreSame(second, grid.SelectedObject);
                Assert.AreSame(second, grid.SelectedItem.RowObject);
                grid.RefreshObject(second);
                grid.RefreshObjects(new[] { first, second });
                Assert.AreSame(second, grid.SelectedObject);
                Assert.AreEqual(0, first.Writes);
                Assert.AreEqual(0, second.Writes);

                grid.DataSource = new List<AdapterRow>();
                Assert.AreEqual(0, grid.Items.Count);
                Assert.IsNull(grid.SelectedObject);
            });
        }

        private static DataListView CreateGrid()
        {
            var grid = new DataListView
            {
                BindingContext = new BindingContext(),
                View = View.Details,
                MultiSelect = false,
                ShowGroups = false
            };
            _ = grid.Handle;
            return grid;
        }

        private static void RunSta(Action action)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "STA grid test did not complete.");
            failure?.Throw();
        }

        public sealed class AdapterRow
        {
            private bool enabled;

            public AdapterRow(string name, bool enabled)
            {
                Name = name;
                this.enabled = enabled;
            }

            [OLVColumn("Enabled", CheckBoxes = true, IsEditable = false, DisplayIndex = 0)]
            public bool Enabled
            {
                get => enabled;
                set { Writes++; enabled = value; }
            }

            [OLVColumn("Network Connections", DisplayIndex = 1)]
            public string Name { get; }

            [OLVIgnore]
            public int Writes { get; private set; }
        }
    }
}
