using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Forms;
using BrightIdeasSoftware;
using Dzmac.DTO;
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

        [TestMethod]
        public void ReadOnlyStatus_MouseAndSpaceDoNotWriteModel()
        {
            RunSta(() =>
            {
                using var grid = CreateGrid();
                var row = new AdapterRow("Alpha", true);
                grid.DataSource = new List<AdapterRow> { row };
                grid.SelectedObject = row;
                var column = grid.AllColumns.Single(x => x.AspectName == nameof(AdapterRow.Enabled));
                var item = grid.SelectedItem;
                grid.ClickCheckbox(item, column);
                grid.PressSpace();
                Assert.IsTrue(row.Enabled);
                Assert.AreEqual(0, row.Writes);
            });
        }

        [TestMethod]
        public void ActualModel_DeclaresSixColumnsAndReadOnlyStatus()
        {
            var columns = typeof(NetworkConnection).GetProperties()
                .Select(p => (Property: p, Column: (OLVColumnAttribute?)Attribute.GetCustomAttribute(p, typeof(OLVColumnAttribute))))
                .Where(x => x.Column != null)
                .OrderBy(x => x.Column!.DisplayIndex)
                .ToArray();
            CollectionAssert.AreEqual(new[] { "Enabled", "ConnectionName", "Changed", "MacAddress", "LinkStatus", "Speed" },
                columns.Select(x => x.Property.Name).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4, 5 }, columns.Select(x => x.Column!.DisplayIndex).ToArray());
            Assert.IsTrue(columns[0].Column!.CheckBoxes);
            Assert.IsFalse(columns[0].Column!.IsEditable);
            Assert.IsFalse(columns[0].Property.CanWrite);
        }

        [TestMethod]
        public void Rebinding_ReplacesRowsWithoutRetainingOldSelection()
        {
            RunSta(() =>
            {
                using var grid = CreateGrid();
                var oldRow = new AdapterRow("Alpha", true);
                var newRow = new AdapterRow("Alpha", false);
                grid.DataSource = new List<AdapterRow> { oldRow };
                grid.SelectedObject = oldRow;

                grid.DataSource = new List<AdapterRow> { newRow };
                Assert.AreEqual(1, grid.Items.Count);
                Assert.AreSame(newRow, grid.GetItem(0).RowObject);
                Assert.AreNotSame(oldRow, grid.SelectedObject);
                grid.SelectedObject = newRow;
                Assert.AreSame(newRow, grid.SelectedObject);
                Assert.AreEqual(0, oldRow.Writes);
                Assert.AreEqual(0, newRow.Writes);
            });
        }

        [TestMethod]
        public void Sorting_PreservesSelectedModelIdentity()
        {
            RunSta(() =>
            {
                using var grid = CreateGrid();
                var first = new AdapterRow("Zulu", true);
                var second = new AdapterRow("Alpha", false);
                grid.DataSource = new List<AdapterRow> { first, second };
                grid.SelectedObject = first;
                var column = grid.AllColumns.Single(x => x.AspectName == nameof(AdapterRow.Name));

                grid.Sort(column, SortOrder.Ascending);
                Assert.AreSame(second, grid.GetItem(0).RowObject);
                Assert.AreSame(first, grid.SelectedObject);
                grid.Sort(column, SortOrder.Descending);
                Assert.AreSame(first, grid.GetItem(0).RowObject);
                Assert.AreSame(first, grid.SelectedObject);
            });
        }

        private sealed class TestGrid : DataListView
        {
            public void ClickCheckbox(OLVListItem item, OLVColumn column)
            {
                var hit = new OlvListViewHitTestInfo(item, null, 8, null, column.Index);
                hit.HitTestLocation = HitTestLocation.CheckBox;
                ProcessLButtonDown(hit);
            }

            public void PressSpace()
            {
                var message = Message.Create(Handle, 0x0100, (IntPtr)Keys.Space, IntPtr.Zero);
                HandleKeyDown(ref message);
            }
        }

        private static TestGrid CreateGrid()
        {
            var grid = new TestGrid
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
