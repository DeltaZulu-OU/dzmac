using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BrightIdeasSoftware;
using Dzmac.Core;
using Dzmac.Core.Presets;
using Dzmac.Core.Reporting;
using Dzmac.DTO;
using Dzmac.Properties;

namespace Dzmac.Forms
{
    internal partial class MainForm : Form
    {
        private readonly struct PerformanceSample
        {
            public double Value { get; }

            public PerformanceSample(double value)
            {
                Value = value;
            }
        }

        private const string zeroMacValue = "00-00-00-00-00-00";
        private const int performanceSampleCapacity = 120;
        private const int performanceRefreshMs = 1000;
        private const int vendorComboBatchSize = 200;
        private const int vendorComboLoadAheadThreshold = 20;
        private const string adapterLogSource = "adapter";
        private const string filters = "TPF Preset Files (*.tpf)|*.tpf|All Files (*.*)|*.*";
        private const string targetStateLogSource = "targetState";
        private readonly ToolTip _connectionDetailsTooltip;
        private readonly VendorList _vm;
        private readonly AdapterAdminService _adminService;
        private readonly object _performanceBufferSync = new object();
        private readonly System.Windows.Forms.Timer _loadingProgressTimer;
        private readonly System.Windows.Forms.Timer _performanceTimer;
        private readonly PerformanceSample[] _receivedSamples = new PerformanceSample[performanceSampleCapacity];
        private readonly PerformanceSample[] _sentSamples = new PerformanceSample[performanceSampleCapacity];
        private readonly double[] _receivedPaintBuffer = new double[performanceSampleCapacity];
        private readonly double[] _sentPaintBuffer = new double[performanceSampleCapacity];
        private int _sampleCount;
        private int _sampleWriteIndex;
        private NetworkInterface? _selectedNetworkInterface;
        private long? _previousReceivedBytes;
        private long? _previousSentBytes;
        private long _peakReceivedBitsPerSecond;
        private long _peakSentBitsPerSecond;
        private long _previousPerformanceTimestamp;
        private string? _performanceHistoryConfigId;
        private bool _isRefreshing;
        private readonly AdapterOperationGate _adapterOperations = new AdapterOperationGate();
        private bool _gridBindingValid = true;
        private readonly List<NetworkConnection> _unreleasedConnections = new List<NetworkConnection>();
        private bool _isVendorListLoading;
        private bool _isVendorListReady;
        private bool _isVendorComboLoading;
        private bool _isAppendingVendorBatch;
        private bool _isStartupInitialized;
        private bool _locallyAdministered;
        private bool _persistOriginalMacRecord = true;
        private bool _reenableOnChange;
        private CancellationTokenSource? _refreshCancellation = new CancellationTokenSource();
        private CancellationTokenSource? _vendorRefreshCancellation = new CancellationTokenSource();
        private NetworkConnection? _selected;
        private IReadOnlyDictionary<string, NetworkInterface> _networkInterfacesById = new ReadOnlyDictionary<string, NetworkInterface>(new Dictionary<string, NetworkInterface>());
        private List<Vendor>? _vendorComboItems;
        private int _vendorComboLoadedCount;
        private readonly List<TpfPreset> _presets = new List<TpfPreset>();
        private string? _currentPresetFilePath;
        private readonly string? _startupPresetPath;

        public MainForm(string? startupPresetPath = null)
        {
            _vm = new VendorList();
            _adminService = new AdapterAdminService();
            _connectionDetailsTooltip = new ToolTip();
            _startupPresetPath = startupPresetPath;
            InitializeComponent();
            Icon = AppIconProvider.GetIcon();
            ConfigureV1Surface();
            _loadingPanel!.BringToFront();
            _loadingPanel.Visible = true;
            _loadingProgressTimer = new System.Windows.Forms.Timer { Interval = 60 };
            _loadingProgressTimer.Tick += LoadingProgressTimer_Tick;
            _loadingProgressTimer.Start();
            _performanceTimer = new System.Windows.Forms.Timer { Interval = performanceRefreshMs };
            _performanceTimer.Tick += PerformanceTimer_Tick;

            InfoTabs!.SelectedIndexChanged += InfoTabs_SelectedIndexChanged;
            Shown += MainForm_Shown;
            ConnectionsGrid!.EmptyListMsg = Resources.StatusNoAdaptersLoaded;
            VendorComboBox!.Enabled = false;
            VendorComboBox.DropDown += VendorComboBox_DropDown;
            VendorComboBox.SelectionChangeCommitted += VendorComboBox_SelectionChangeCommitted;
            VendorComboBox.SelectedIndexChanged += VendorComboBox_SelectedIndexChanged;
            VendorComboBox.MouseWheel += VendorComboBox_MouseWheel;
            VendorComboBox.KeyDown += VendorComboBox_KeyDown;
            PersistentAddressCheckBox!.Checked = true;
            _currentPresetFilePath = !string.IsNullOrWhiteSpace(_startupPresetPath)
                ? _startupPresetPath
                : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "default.tpf");
            _presetListBox!.SelectedIndexChanged += (_, __) => BindSelectedPresetDetails();
            _presetNewButton!.Click += PresetNewButton_Click;
            _presetEditButton!.Click += PresetEditButton_Click;
            _presetDeleteButton!.Click += PresetDeleteButton_Click;
            _presetApplyButton!.Click += PresetApplyButton_Click;
            LoadPresetFileIfExists(_currentPresetFilePath, mustExist: !string.IsNullOrWhiteSpace(_startupPresetPath));
            UpdateSelectionState();
        }

        internal List<NetworkConnection>? NetworkConnections { get; set; }

        #region EventHandlers

        private void AboutItem_Click(object sender, EventArgs e) => new AboutBox().Show(this);

        private void AssociateItem_Click(object sender, EventArgs e)
        {
            var executablePath = Application.ExecutablePath;
            var approvalResult = MessageBox.Show(
                this,
                Resources.TpfAssociationApprovalMessage,
                Resources.TpfAssociationApproval_Title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (approvalResult != DialogResult.Yes)
            {
                return;
            }

            try
            {
                TpfFileAssociationService.AssociateWithCurrentUser(executablePath);
                MainStatusBar!.Text = "Associated .tpf files with dzmac for current user.";
                _ = MessageBox.Show("Successfully associated .tpf files with dzmac.", Resources.Success_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MainStatusBar!.Text = "Failed to associate .tpf files.";
                _ = MessageBox.Show(ex.Message, Resources.Failure_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void AutoStartCheckBox_CheckedChanged(object sender, EventArgs e) => _reenableOnChange = AutoStartCheckBox!.Checked;

        private async void ChangeMacButton_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(ChangeMacButton_ClickCore);

        private async Task ChangeMacButton_ClickCore()
        {
            var selected = _selected;
            if (selected is null)
            {
                return;
            }

            var targetMac = macTextBox!.Text.Replace("-", string.Empty).Replace(":", string.Empty);

            // Ignore default value to prevend accidents
            if (targetMac.Equals(zeroMacValue))
            {
                return;
            }

            if (!MacAddress.IsValidMac(targetMac))
            {
                _ = MessageBox.Show(Resources.MacAddressInvalid, Resources.MacAddressChange_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var target = new MacAddress(targetMac);
            var progress = new Progress<string>(status => MainStatusBar!.Text = status);
            ChangeMacButton!.Enabled = false;
            RestoreMacButton!.Enabled = false;
            MainStatusBar!.Text = $"Applying MAC address for {selected.Name}...";
            var persistOriginalMacRecord = _persistOriginalMacRecord;
            var allowCompatiblePrefixRetry = ZeroTwoCheckBox!.Checked;
            await Task.Yield();

            try
            {
                var updateResult = await Task.Run(() => MacRotationService.TryRotateMac(selected.Adapter, target, persistOriginalMacRecord, progress, allowCompatiblePrefixRetry: allowCompatiblePrefixRetry), _refreshCancellation!.Token);
                if (updateResult.Success)
                {
                    var successMessage = updateResult.Message == "OK"
                        ? Resources.MacAddressUpdateSuccess
                        : $"{Resources.MacAddressUpdateSuccess}{Environment.NewLine}{Environment.NewLine}{updateResult.Message}";
                    _ = MessageBox.Show(successMessage, Resources.MacAddressChange_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    _ = RefreshConnectionsBackground();
                }
                else
                {
                    _ = MessageBox.Show(updateResult.Message, Resources.MacAddressChange_Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                MainStatusBar.Text = Resources.Failure_Title;
                _ = MessageBox.Show(ex.Message, Resources.MacAddressChange_Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UpdateSelectionState();
            }
        }

        private void CheckUpdateItem_Click(object sender, EventArgs e) => NotImplemented();

        private void CliParamsHelpItem_Click(object sender, EventArgs e) => new CommandLineParametersHelpForm().Show(this);

        private void ConnectionsGrid_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_isRefreshing || !_gridBindingValid)
            {
                return;
            }

            if (ConnectionsGrid?.SelectedItem is not null)
            {
                // The event is triggered twice:
                // First one is a reset event where index is 0xffffff (-1),
                // and the second is the actual value.
                if (ConnectionsGrid.SelectedItem.Index != -1)
                {
                    var row = ConnectionsGrid.SelectedItem.RowObject as NetworkConnection;
                    _selected = row;
                    BindSelection();
                }
            }
            else
            {
                _selected = null;
                BindSelection();
            }
        }

        private void DeleteItem_Click(object sender, EventArgs e)
        {
            if (_selected is null)
            {
                return;
            }

            var selected = _selected;
            var selectedAdapterName = selected.Name;
            Diagnostics.Info("adapter_registry_delete_requested", (adapterLogSource, selectedAdapterName));
            var confirmResult = MessageBox.Show(
                $"Are you sure you want to delete '{selectedAdapterName}' from the registry?\n\nThis can make Windows reinstall the adapter after a reboot or hardware re-scan.",
                Resources.ConfirmRegistryDelete_Title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirmResult != DialogResult.Yes)
            {
                MainStatusBar!.Text = $"Registry delete canceled for {selectedAdapterName}.";
                Diagnostics.Info("adapter_registry_delete_cancelled", (adapterLogSource, selectedAdapterName));
                return;
            }

            MainStatusBar!.Text = $"Deleting {selectedAdapterName} from registry...";
            var result = _adminService.DeleteAdapterFromRegistry(selected.Adapter);
            if (result.IsSuccess)
            {
                MainStatusBar.Text = $"Deleted {selectedAdapterName} from registry.";
                Diagnostics.Info("adapter_registry_delete_succeeded", (adapterLogSource, selectedAdapterName));
                _ = MessageBox.Show(Resources.AdapterRegistryDeleteSuccess, Resources.DeleteAdapter_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                _ = RefreshConnectionsBackground();
                return;
            }

            MainStatusBar.Text = $"Failed to delete {selectedAdapterName} from registry.";
            Diagnostics.Warning("adapter_registry_delete_failed", result.Message, (adapterLogSource, selectedAdapterName), ("operationCode", result.Code.ToString()));
            _ = MessageBox.Show(
                $"Failed to delete network adapter from registry.\n\n{result.Message}",
                Resources.DeleteAdapterFailed_Title,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        private void Dhcp4EnabledItem_Click(object sender, EventArgs e)
        {
            if (_selected is null)
            {
                return;
            }

            if (DhcpEnabledItem!.Checked)
            {
                if (_adminService.SetDhcpEnabled(_selected.Adapter, false).IsSuccess)
                {
                    DhcpEnabledItem.Checked = false;
                }
            }
            else
            {
                if (_adminService.SetDhcpEnabled(_selected.Adapter, true).IsSuccess)
                {
                    DhcpEnabledItem.Checked = true;
                }
            }

            _ = RefreshConnectionsBackground();
        }

        private async void DhcpReleaseIpItem_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(DhcpReleaseIpItem_ClickCore);

        private async Task DhcpReleaseIpItem_ClickCore()
        {
            if (_selected is null)
            {
                return;
            }

            var selectedDetail = _selected;
            await RunDhcpActionAsync(
                selectedDetail,
                actionName: "release IP",
                inProgressText: "Releasing the IP for",
                successText: "Released the IP for",
                failureText: "Failed to release the IP for",
                action: () => _adminService.ReleaseDhcpLease(selectedDetail.Adapter));
        }

        private async void DhcpRenewIpItem_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(DhcpRenewIpItem_ClickCore);

        private async Task DhcpRenewIpItem_ClickCore()
        {
            if (_selected is null)
            {
                return;
            }

            var selectedDetail = _selected;
            await RunDhcpActionAsync(
                selectedDetail,
                actionName: "renew IP",
                inProgressText: "Renewing the IP for",
                successText: "Renewed the IP for",
                failureText: "Failed to renew the IP for",
                action: () => _adminService.RenewDhcpLease(selectedDetail.Adapter));
        }

        private void ExitItem_Click(object sender, EventArgs e) => Close();

        private void ExportPresetItem_Click(object sender, EventArgs e)
        {
            if (_presets.Count == 0)
            {
                MessageBox.Show("There are no presets to export.", Resources.Information_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var picker = new PresetSelectionDialog("Export Presets", _presets);
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedIndices.Count == 0)
            {
                return;
            }

            using var saveDialog = new SaveFileDialog
            {
                Filter = filters,
                DefaultExt = "tpf",
                AddExtension = true,
                FileName = System.IO.Path.GetFileName(_currentPresetFilePath)
            };

            if (saveDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            var exportFile = new TpfFile();
            foreach (var selectedIndex in picker.SelectedIndices)
            {
                exportFile.Presets.Add(ClonePreset(_presets[selectedIndex]));
            }

            exportFile.SelectedPresetIndex = 0;
            TpfSerializer.Save(saveDialog.FileName, exportFile);
            MainStatusBar!.Text = $"Exported {exportFile.Presets.Count} preset(s) to {saveDialog.FileName}.";
        }

        private void ExportReportItem_Click(object sender, EventArgs e)
        {
            if (NetworkConnections is null || NetworkConnections.Count == 0)
            {
                _ = MessageBox.Show(Resources.NoAdaptersToExport, Resources.ExportTextReport_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var dialog = new SaveFileDialog();
            dialog.Title = Resources.ExportTextReport_Title;
            dialog.Filter = Resources.ExportFileFilter;
            dialog.DefaultExt = "txt";
            dialog.FileName = $"dzmac-Text-Report-{DateTime.Now:yyyyMMdd-HHmmss}.txt";

            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            try
            {
                var report = BuildTextReport();
#pragma warning disable SEC0116 // Path Tampering Unvalidated File Path
                System.IO.File.WriteAllText(dialog.FileName, report, Encoding.UTF8);
#pragma warning restore SEC0116 // Path Tampering Unvalidated File Path
                MainStatusBar!.Text = $"Report exported: {dialog.FileName}";
            }
            catch (Exception ex)
            {
                MainStatusBar!.Text = Resources.ExportFailed;
                _ = MessageBox.Show(ex.Message, Resources.ExportTextReport_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

#pragma warning disable S1075

        private void HelpTopicsItem_Click(object sender, EventArgs e) => VisitUrl("https://github.com/DeltaZulu-OU/dzmac/wiki/Help");

#pragma warning restore S1075

        private void ImportPresetItem_Click(object sender, EventArgs e)
        {
            using var openDialog = new OpenFileDialog
            {
                Filter = filters,
                DefaultExt = "tpf",
                CheckFileExists = true
            };

            if (openDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            TpfFile imported;
            try
            {
                imported = TpfSerializer.Load(openDialog.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Import Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (imported.Presets.Count == 0)
            {
                MessageBox.Show("The selected file does not contain importable presets.", "Import Preset", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var picker = new PresetSelectionDialog("Import Presets", imported.Presets);
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedIndices.Count == 0)
            {
                return;
            }

            var importedCount = 0;
            var duplicatePresetNames = new List<string>();
            foreach (var selectedIndex in picker.SelectedIndices)
            {
                var importedPreset = imported.Presets[selectedIndex];
                if (IsDuplicatePresetName(importedPreset.Name))
                {
                    duplicatePresetNames.Add(importedPreset.Name);
                    continue;
                }

                _presets.Add(ClonePreset(importedPreset));
                importedCount++;
            }

            if (duplicatePresetNames.Count > 0)
            {
                var duplicateList = string.Join(Environment.NewLine, duplicatePresetNames.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => $"- {name}"));
                MessageBox.Show(
                    $"Cannot import presets with duplicate names:{Environment.NewLine}{duplicateList}",
                    "Import Preset",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            if (importedCount == 0)
            {
                MainStatusBar!.Text = "No presets were imported due to duplicate names.";
                return;
            }

            BindPresetList();
            MainStatusBar!.Text = $"Imported {importedCount} preset(s) from {openDialog.FileName}.";
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_adapterOperations.IsActive && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                return;
            }

            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _vendorRefreshCancellation?.Cancel();
            _vendorRefreshCancellation?.Dispose();
            _performanceTimer.Stop();
            _performanceTimer.Dispose();
            _loadingProgressTimer?.Stop();
            _loadingProgressTimer?.Dispose();
            DisposeConnections(NetworkConnections);
            DisposeConnections(_unreleasedConnections);
            _connectionDetailsTooltip?.Dispose();
            _vm?.Dispose();
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            ShowSpeedInKBytesPerSecItem!.Checked = Settings.Default.ShowSpeedInKBytesPerSec;
            ShowAllAdaptersItem!.Checked = Settings.Default.ShowAllAdapters;
        }

        private void MainForm_Shown(object sender, EventArgs e)
        {
            if (_isStartupInitialized)
            {
                return;
            }

            _isStartupInitialized = true;
            Application.Idle += MainForm_InitializeStartupOnIdleAsync;
        }

        private async void MainForm_InitializeStartupOnIdleAsync(object sender, EventArgs e)
        {
            Application.Idle -= MainForm_InitializeStartupOnIdleAsync;
            await InitializeStartupAsync();
        }

        private async Task InitializeStartupAsync()
        {
            try
            {
                var interfaceCacheTask = InitializeNetworkInterfaceCacheAsync();
                var refreshTask = RefreshConnectionsBackground(clearListWhileLoading: true);
                _ = LoadVendorsInBackground();
                await Task.WhenAll(interfaceCacheTask, refreshTask);
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    MainStatusBar!.Text = Resources.StartupFailed;
                    _ = MessageBox.Show(ex.Message, Resources.InitializationError_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private async Task RunDhcpActionAsync(NetworkConnection selectedDetail, string actionName, string inProgressText, string successText, string failureText, Func<AdapterAdminResult> action)
        {
            var selectedAdapterName = selectedDetail.Name;
            MainStatusBar!.Text = $"{inProgressText} {selectedAdapterName}...";

            var operationResult = await Task.Run(() => action(), _refreshCancellation!.Token);
            var operationMessage = operationResult.Message;

            if (operationResult.IsSuccess)
            {
                MainStatusBar.Text = $"{successText} {selectedAdapterName}.";
                MessageBox.Show(operationMessage, Resources.Success_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            MainStatusBar.Text = $"{failureText} {selectedAdapterName}.";
            var failureDetail = $"{operationMessage} (Code: {operationResult.Code})";
            MessageBox.Show(failureDetail, Resources.Failure_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Diagnostics.Warning("dhcp_action_failed", $"Could not {actionName} for '{selectedAdapterName}'. {operationMessage}", ("operationCode", operationResult.Code.ToString()));
        }

        private void MainForm_Resize(object sender, EventArgs e) => ConnectionsGrid!.AutoResizeColumns();

        private void LoadingProgressTimer_Tick(object sender, EventArgs e)
        {
            if (_loadingProgressBar is null || IsDisposed)
            {
                return;
            }

            var nextValue = _loadingProgressBar.Value + 3;
            _loadingProgressBar.Value = nextValue > _loadingProgressBar.Maximum ? _loadingProgressBar.Minimum : nextValue;
        }

        private void NetworkConnectionsItem_Click(object sender, EventArgs e) => OpenNetworkConnections();

        private void SetConnectionDetailValue(Label? label, string? value)
        {
            if (label is null)
            {
                return;
            }
            var displayValue = string.IsNullOrWhiteSpace(value) ? "..." : value;
            label.Text = displayValue;
            _connectionDetailsTooltip.SetToolTip(label, displayValue == "..." ? string.Empty : displayValue);
        }

        private void InfoTabs_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_selected is null)
            {
                StopPerformanceMonitoring();
                return;
            }

            if (!IsPerformanceTabVisible())
            {
                StopPerformanceMonitoring(resetPerformanceState: false);
                return;
            }

            RestartPerformanceMonitoring(_selected.ConfigId);
        }

        private void OpenPresetItem_Click(object sender, EventArgs e)
        {
            using var openDialog = new OpenFileDialog
            {
                Filter = filters,
                DefaultExt = "tpf",
                CheckFileExists = true
            };

            if (openDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            LoadPresetFileIfExists(openDialog.FileName, mustExist: true);
        }

        private void PersistentAddressCheckBox_CheckedChanged(object sender, EventArgs e) => _persistOriginalMacRecord = PersistentAddressCheckBox?.Checked ?? false;

        private void RandomMacButton_Click(object sender, EventArgs e)
        {
            if (_selected is null)
            {
                return;
            }

            if (!_isVendorListReady)
            {
                _ = MessageBox.Show(Resources.VendorListStillLoading, Resources.VendorListLoading_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Vendor randomVendor;
            try
            {
                randomVendor = _vm.GetRandom();
            }
            catch (DzmacException ex)
            {
                _ = MessageBox.Show(ex.Message, Resources.VendorListUnavailable_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var randomMac = NetworkConnection.GetRandom(randomVendor.Oui);

            var matchedVendor = _vm.FindByMac(randomMac, _locallyAdministered);
            var vendorDisplayName = matchedVendor?.VendorName ?? randomVendor.VendorName;
            VendorComboBox!.SelectedItem = null;
            VendorComboBox.Text = vendorDisplayName;

            if (_locallyAdministered)
            {
                randomMac = randomMac.AsLocallyAdministered();
            }

            macTextBox!.Text = randomMac.ToString(MacAddress.MacDelimiter.Colon);
        }

        private async void RefreshItem_Click(object sender, EventArgs e) => await RefreshConnectionsBackground();

        private async void VendorComboBox_DropDown(object sender, EventArgs e) => await EnsureVendorComboDataSourceAsync();

        private void VendorComboBox_SelectionChangeCommitted(object sender, EventArgs e)
        {
            if (VendorComboBox!.SelectedItem is not Vendor selectedVendor)
            {
                return;
            }

            var selectedVendorName = selectedVendor.VendorName;
            BeginInvoke(new Action(() => {
                if (IsDisposed)
                {
                    return;
                }

                ResetVendorComboData(selectedVendorName);
            }));
        }

        private async void VendorComboBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.PageDown || e.KeyCode == Keys.End)
            {
                await TryLoadNextVendorBatchIfNeededAsync();
            }
        }

        private async void VendorComboBox_MouseWheel(object sender, MouseEventArgs e) => await TryLoadNextVendorBatchIfNeededAsync();

        private async void VendorComboBox_SelectedIndexChanged(object sender, EventArgs e) => await TryLoadNextVendorBatchIfNeededAsync();

        private async void RestoreMacButton_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(RestoreMacButton_ClickCore);

        private async Task RestoreMacButton_ClickCore()
        {
            if (_selected is null)
            {
                return;
            }

            var selected = _selected;
            if (!selected.Adapter.Changed)
            {
                return;
            }

            ChangeMacButton!.Enabled = false;
            RestoreMacButton!.Enabled = false;
            MainStatusBar!.Text = $"Restoring original MAC address for {selected.Name}...";
            var reenableOnChange = _reenableOnChange;
            await Task.Yield();

            try
            {
                var resetResult = await Task.Run(() => _adminService.ResetRegistryMac(selected.Adapter), _refreshCancellation!.Token);
                if (resetResult.IsSuccess)
                {
                    MainStatusBar.Text = $"Restored original MAC address for {selected.Name}.";
                    _ = MessageBox.Show(Resources.MacAddressRestoreSuccess, Resources.MacAddressRestore_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);

                    if (reenableOnChange)
                    {
                        _ = await Task.Run(() => _adminService.SetAdapterEnabled(selected.Adapter, false), _refreshCancellation.Token);
                        _ = await Task.Run(() => _adminService.SetAdapterEnabled(selected.Adapter, true), _refreshCancellation.Token);
                    }

                    _ = RefreshConnectionsBackground();
                }
                else
                {
                    MainStatusBar.Text = $"Failed to restore original MAC address for {selected.Name}.";
                    _ = MessageBox.Show(Resources.MacAddressRestoreFailed, Resources.MacAddressRestore_Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                MainStatusBar.Text = Resources.Failure_Title;
                _ = MessageBox.Show(ex.Message, Resources.MacAddressRestore_Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UpdateSelectionState();
            }
        }

        private void SavePresetAsItem_Click(object sender, EventArgs e)
        {
            using var saveDialog = new SaveFileDialog
            {
                Filter = filters,
                DefaultExt = "tpf",
                AddExtension = true,
                FileName = System.IO.Path.GetFileName(_currentPresetFilePath)
            };

            if (saveDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            _currentPresetFilePath = saveDialog.FileName;
            SavePresetsToCurrentPath();
        }

        private void SavePresetItem_Click(object sender, EventArgs e) => SavePresetsToCurrentPath();

        private void ShowSpeedInKBytesPerSecItem_CheckedChanged(object sender, EventArgs e)
        {
            var showSpeedInKBytesPerSec = ShowSpeedInKBytesPerSecItem!.Checked;
            Settings.Default.ShowSpeedInKBytesPerSec = showSpeedInKBytesPerSec;
            Settings.Default.Save();

            if (NetworkConnections is null || NetworkConnections.Count == 0)
            {
                return;
            }

            foreach (var networkConnection in NetworkConnections)
            {
                networkConnection.ShowSpeedInKBytesPerSec = showSpeedInKBytesPerSec;
            }

            ConnectionsGrid!.BeginUpdate();
            try
            {
                ConnectionsGrid.RefreshObjects(NetworkConnections);
            }
            finally
            {
                ConnectionsGrid.EndUpdate();
            }
        }

        private async void ShowAllAdaptersItem_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.ShowAllAdapters = ShowAllAdaptersItem!.Checked;
            Settings.Default.Save();
            await RefreshConnectionsBackground();
        }

        private async void ToggleAdapterEnabledItem_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(ToggleAdapterEnabledItem_ClickCore);

        private async Task ToggleAdapterEnabledItem_ClickCore()
        {
            if (ConnectionsGrid?.SelectedObject is not NetworkConnection selectedConnection)
            {
                return;
            }

            await ToggleAdapterEnabledAsync(selectedConnection);
        }

        private async void UpdateOuiItem_ClickAsync(object sender, EventArgs e)
        {
            var result = MessageBox.Show(Resources.OuiDownloadConfirmMessage, Resources.UpdateOui_Title, MessageBoxButtons.YesNo);

            if (result != DialogResult.Yes)
            {
                return;
            }

            MainStatusBar!.Text = Resources.StatusDownloadingOui;
            _vendorRefreshCancellation?.Cancel();
            _vendorRefreshCancellation?.Dispose();
            _vendorRefreshCancellation = new CancellationTokenSource();

            try
            {
                await _vm.RefreshAsync(_vendorRefreshCancellation.Token);
                _ = MessageBox.Show(Resources.VendorListUpdated, Resources.UpdateOui_Title, MessageBoxButtons.OK);
                ResetVendorComboData();
                MainStatusBar.Text = Resources.StatusReady;
            }
            catch (OperationCanceledException)
            {
                MainStatusBar.Text = Resources.StatusVendorListUpdateCancelled;
            }
            catch (Exception ex)
            {
                MainStatusBar.Text = Resources.StatusVendorListUpdateFailed;
                _ = MessageBox.Show(ex.Message, Resources.UpdateOui_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void WikiLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            WikiLink!.LinkVisited = true;
#pragma warning disable S1075
            const string Url = "https://github.com/DeltaZulu-OU/dzmac/wiki/Help#why-does-setting-the-first-octet-to-02-help-with-some-wi-fi-mac-changes";
#pragma warning restore S1075
            VisitUrl(Url);
        }

        private void ZeroTwoCheckBox_CheckedChanged(object sender, EventArgs e) => _locallyAdministered = ZeroTwoCheckBox!.Checked;

        #endregion EventHandlers

        #region Private Methods

        private static void DisposeConnections(List<NetworkConnection>? connections)
        {
            if (connections is null)
            {
                return;
            }

            foreach (var networkConnection in connections)
            {
                networkConnection.Dispose();
            }
        }

        /// <summary>
        ///     A placeholder method for events not implemented.
        /// </summary>
        private static void NotImplemented() => _ = MessageBox.Show(Resources.NotImplemented, Resources.Information_Title, MessageBoxButtons.OK, MessageBoxIcon.Information);

        private static void OpenNetworkConnections()
        {
            try
            {
#pragma warning disable S4036, SEC0031 // Command Injection Process Start
                _ = Process.Start(new ProcessStartInfo
                {
                    FileName = "ncpa.cpl",
                    UseShellExecute = true
                });
#pragma warning restore SEC0031 // Command Injection Process Start
#pragma warning restore S4036
            }
            catch (Exception ex)
            {
                _ = MessageBox.Show($"Unable to open Network Connections.{Environment.NewLine}{Environment.NewLine}{ex.Message}", Resources.NetworkConnections_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static void PopulateSingleValueRows(ListView? listView, IEnumerable<string> values, string fallback)
        {
            if (listView is null)
            {
                return;
            }

            listView.BeginUpdate();
            listView.Items.Clear();

            foreach (var value in values)
            {
                listView.Items.Add(new ListViewItem(value));
            }

            if (listView.Items.Count == 0)
            {
                listView.Items.Add(new ListViewItem(fallback));
            }

            listView.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            listView.EndUpdate();
        }

        private static void VisitUrl(string url)
        {
            try
            {
#pragma warning disable SEC0031 // Command Injection Process Start
                _ = Process.Start(url);
#pragma warning restore SEC0031 // Command Injection Process Start
            }
            catch
            {
                // ignore
            }
        }

        private void BindIpAddressDetails()
        {
            if (Ipv4AddressListView is null)
            {
                return;
            }

            PopulateIpv4AddressRows(_selected?.Ipv4Addresses ?? Array.Empty<AdapterIpv4Address>());
            PopulateSingleValueRows(Ipv4GatewayListView, _selected?.Ipv4Gateways ?? Array.Empty<string>(), Resources.FallbackNoIpv4Gateway);
            PopulateSingleValueRows(Ipv4DnsListView, _selected?.Ipv4DnsServers ?? Array.Empty<string>(), Resources.FallbackNoIpv4DnsServer);

            PopulateIpv6AddressRows(_selected?.Ipv6Addresses ?? Array.Empty<AdapterIpv6Address>());
            PopulateSingleValueRows(Ipv6GatewayListView, _selected?.Ipv6Gateways ?? Array.Empty<string>(), Resources.FallbackNoIpv6Gateway);
            PopulateSingleValueRows(Ipv6DnsListView, _selected?.Ipv6DnsServers ?? Array.Empty<string>(), Resources.FallbackNoIpv6DnsServer);
        }

        private void BindSelection()
        {
            var hasSelection = _selected is not null;
            if (!hasSelection)
            {
                SetConnectionDetailValue(ConnectionValueTextbox, null);
                SetConnectionDetailValue(DeviceValueTextbox, null);
                SetConnectionDetailValue(HardwareIdValueTextbox, null);
                SetConnectionDetailValue(ConfigIdValueTextbox, null);
                SetConnectionDetailValue(Ipv4ValueTextbox, null);
                SetConnectionDetailValue(Ipv6ValueTextbox, null);
                SetConnectionDetailValue(OriginalMacValueTextbox, null);
                SetConnectionDetailValue(OriginalMacVendorTextbox, null);
                SetConnectionDetailValue(ActiveMacValueTextbox, null);
                SetConnectionDetailValue(ActiveMacVendorTextbox, null);
                DhcpEnabledItem!.Checked = false;
                BindIpAddressDetails();
                StopPerformanceMonitoring();
                UpdateSelectionState();
                return;
            }

            SetConnectionDetailValue(ConnectionValueTextbox, _selected!.Name);
            SetConnectionDetailValue(DeviceValueTextbox, _selected.Device);
            SetConnectionDetailValue(HardwareIdValueTextbox, _selected.HardwareId);
            SetConnectionDetailValue(ConfigIdValueTextbox, _selected.ConfigId);
            SetConnectionDetailValue(Ipv4ValueTextbox, _selected.IPv4Status);
            SetConnectionDetailValue(Ipv6ValueTextbox, _selected.IPv6Status);
            SetConnectionDetailValue(OriginalMacValueTextbox, _selected.OriginalMac);
            SetConnectionDetailValue(OriginalMacVendorTextbox, _selected.OriginalVendor);
            SetConnectionDetailValue(ActiveMacValueTextbox, _selected.ActiveMac);
            SetConnectionDetailValue(ActiveMacVendorTextbox, _selected.ActiveVendor);
            DhcpEnabledItem!.Checked = _selected.IsDhcpEnabled;
            BindIpAddressDetails();
            if (IsPerformanceTabVisible())
            {
                RestartPerformanceMonitoring(_selected.ConfigId);
            }
            UpdateSelectionState();
        }

        private void ConfigureV1Surface()
        {
            // Keep v1 UI surface aligned with implemented feature set.
            ExportReportItem!.Visible = true;
            toolStripSeparator1!.Visible = true;
            OpenPresetItem!.Visible = true;
            SavePresetItem!.Visible = true;
            SavePresetAsItem!.Visible = true;
            toolStripSeparator2!.Visible = true;
            ImportPresetItem!.Visible = true;
            ExportPresetItem!.Visible = true;
            AssociateItem!.Visible = true;
            toolStripSeparator7!.Visible = false;
            CliParamsHelpItem!.Visible = true;
            toolStripSeparator6!.Visible = true;
            CheckUpdateItem!.Visible = false;

            PersistentAddressCheckBox!.Visible = true;
        }

        private void PresetNewButton_Click(object sender, EventArgs e)
        {
            var draft = new TpfPreset
            {
                Name = string.Empty,
                MacMode = TpfMacMode.Original,
                CustomMac = string.Empty,
                Ipv4 = null
            };
            using var dialog = new PresetEditorDialog("Create New Preset", draft, startBlank: true);
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            if (IsDuplicatePresetName(dialog.Preset.Name))
            {
                MessageBox.Show(
                    $"A preset named '{dialog.Preset.Name}' already exists. Please choose a different name.",
                    "Create New Preset",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            _presets.Add(dialog.Preset);
            BindPresetList();
            _presetListBox!.SelectedIndex = _presets.Count - 1;
        }

        private void PresetEditButton_Click(object sender, EventArgs e)
        {
            var selectedIndex = _presetListBox!.SelectedIndex;
            var selected = GetSelectedPreset();
            if (selected is null)
            {
                return;
            }

            using var dialog = new PresetEditorDialog("Edit Preset", selected);
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            if (IsDuplicatePresetName(dialog.Preset.Name, selectedIndex))
            {
                MessageBox.Show(
                    $"A preset named '{dialog.Preset.Name}' already exists. Please choose a different name.",
                    "Edit Preset",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            _presets[selectedIndex] = dialog.Preset;
            BindPresetList();
            _presetListBox.SelectedIndex = selectedIndex;
        }

        private void PresetDeleteButton_Click(object sender, EventArgs e)
        {
            var selectedIndex = _presetListBox!.SelectedIndex;
            if (selectedIndex < 0 || selectedIndex >= _presets.Count)
            {
                return;
            }

            var selectedPreset = _presets[selectedIndex];
            var confirmDelete = MessageBox.Show(
                $"Delete preset '{selectedPreset.Name}'?",
                "Delete Preset",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirmDelete != DialogResult.Yes)
            {
                return;
            }

            _presets.RemoveAt(selectedIndex);
            BindPresetList();
        }

        private async void PresetApplyButton_Click(object sender, EventArgs e) => await RunAdapterOperationAsync(PresetApplyButton_ClickCore);

        private async Task PresetApplyButton_ClickCore()
        {
            var selectedPreset = GetSelectedPreset();
            var selectedConnection = _selected;
            if (_isRefreshing || !_gridBindingValid || selectedPreset is null || selectedConnection is null)
            {
                return;
            }

            var confirmApply = MessageBox.Show(
                $"Apply preset '{selectedPreset.Name}' to '{selectedConnection.Name}'?",
                "Apply Preset",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (confirmApply != DialogResult.Yes)
            {
                return;
            }

            selectedPreset = ClonePreset(selectedPreset);
            var progress = new Progress<string>(status => MainStatusBar!.Text = status);
            MainStatusBar!.Text = $"Applying preset '{selectedPreset.Name}' to '{selectedConnection.Name}'...";
            await Task.Yield();

            var (macApplied, macError) = await Task.Run(() => {
                var success = TryApplyPresetMac(selectedPreset, selectedConnection, progress, out var error);
                return (success, error);
            }, _refreshCancellation!.Token);

            if (!macApplied)
            {
                MessageBox.Show(macError, "Apply Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                MainStatusBar.Text = $"Failed to apply preset '{selectedPreset.Name}' to '{selectedConnection.Name}'.";
                return;
            }

            var (ipv4Applied, ipv4Error) = await Task.Run(() => {
                var success = TryApplyPresetIpv4(selectedPreset.Ipv4, selectedConnection, out var error);
                return (success, error);
            }, _refreshCancellation!.Token);

            if (!ipv4Applied)
            {
                MessageBox.Show(ipv4Error, "Apply Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                MainStatusBar.Text = $"Failed to apply preset '{selectedPreset.Name}' to '{selectedConnection.Name}'.";
                return;
            }

            MainStatusBar.Text = $"Applied preset '{selectedPreset.Name}' successfully.";
            _ = RefreshConnectionsBackground();
        }

        private bool TryApplyPresetMac(TpfPreset preset, NetworkConnection selectedConnection, IProgress<string> progress, out string? error)
        {
            error = string.Empty;

            switch (preset.MacMode)
            {
                case TpfMacMode.Original:
                    var resetResult = _adminService.ResetRegistryMac(selectedConnection.Adapter);
                    if (!resetResult.IsSuccess)
                    {
                        error = $"Failed to restore original MAC address: {resetResult.Message}";
                        return false;
                    }

                    return true;

                case TpfMacMode.Custom:
                    var normalized = (preset.CustomMac ?? string.Empty).Replace("-", string.Empty).Replace(":", string.Empty);
                    if (!MacAddress.IsValidMac(normalized))
                    {
                        error = $"Invalid custom MAC in preset '{preset.Name}'.";
                        return false;
                    }

                    return TryRotateMac(selectedConnection, new MacAddress(normalized), progress, out error, allowCompatiblePrefixRetry: false);

                case TpfMacMode.Random:
                    return TryApplyRandomMac(selectedConnection, useLocallyAdministeredFirstOctet: false, progress, out error);

                case TpfMacMode.RandomWith02:
                    return TryApplyRandomMac(selectedConnection, useLocallyAdministeredFirstOctet: true, progress, out error);

                default:
                    error = $"Unsupported MAC mode: 0x{(byte)preset.MacMode:X2}";
                    return false;
            }
        }

        private bool TryApplyRandomMac(NetworkConnection selectedConnection, bool useLocallyAdministeredFirstOctet, IProgress<string> progress, out string? error)
        {
            Vendor randomVendor;
            try
            {
                randomVendor = _vm.GetRandom();
            }
            catch (Exception ex)
            {
                error = $"Failed to generate random MAC: {ex.Message}";
                return false;
            }

            var randomMac = NetworkConnection.GetRandom(randomVendor.Oui);
            if (useLocallyAdministeredFirstOctet)
            {
                randomMac = randomMac.AsLocallyAdministered();
            }

            return TryRotateMac(selectedConnection, randomMac, progress, out error, allowCompatiblePrefixRetry: useLocallyAdministeredFirstOctet);
        }

        private bool TryRotateMac(NetworkConnection selectedConnection, MacAddress targetMac, IProgress<string> progress, out string error, bool allowCompatiblePrefixRetry)
        {
            error = string.Empty;
            var operation = MacRotationService.TryRotateMac(selectedConnection.Adapter, targetMac, _persistOriginalMacRecord, progress, allowCompatiblePrefixRetry);
            if (operation.Success)
            {
                return true;
            }

            error = operation.Message;
            return false;
        }

        private bool TryApplyPresetIpv4(TpfIpv4Settings? ipv4, NetworkConnection selectedConnection, out string error)
        {
            error = string.Empty;
            if (ipv4?.Enabled != true)
            {
                return true;
            }

            if (!ipv4.IsStatic)
            {
                var dhcpEnableResult = _adminService.SetDhcpEnabled(selectedConnection.Adapter, true);
                if (!dhcpEnableResult.IsSuccess)
                {
                    error = $"Failed to enable DHCPv4: {dhcpEnableResult.Message}";
                    return false;
                }

                return true;
            }

            if (!IpAddressValidator.TryValidateIpv4Address(ipv4.Address, out var normalizedAddress))
            {
                error = $"Invalid IPv4 address '{ipv4.Address}'.";
                return false;
            }

            if (!IpAddressValidator.TryValidateIpv4SubnetMask(ipv4.SubnetMask, out var normalizedSubnet))
            {
                error = $"Invalid IPv4 subnet mask '{ipv4.SubnetMask}'.";
                return false;
            }

            if (!selectedConnection.Adapter.TrySetIPv4Addresses(new[] { normalizedAddress }, new[] { normalizedSubnet }))
            {
                error = "Failed to set static IPv4 address.";
                return false;
            }

            if (ipv4.GatewayEnabled && !string.IsNullOrWhiteSpace(ipv4.DefaultGateway))
            {
                if (!IpAddressValidator.TryValidateIpv4Address(ipv4.DefaultGateway, out var normalizedGateway))
                {
                    error = $"Invalid IPv4 gateway '{ipv4.DefaultGateway}'.";
                    return false;
                }

                if (!selectedConnection.Adapter.TrySetIPv4Gateways(new[] { normalizedGateway }, new[] { ipv4.GatewayMetric }))
                {
                    error = "Failed to set IPv4 default gateway.";
                    return false;
                }
            }

            if (ipv4.DnsEnabled)
            {
                if (!IpAddressValidator.TryValidateIpv4Address(ipv4.PrimaryDnsServer, out var normalizedDns))
                {
                    error = $"Invalid IPv4 DNS server '{ipv4.PrimaryDnsServer}'.";
                    return false;
                }

                if (!selectedConnection.Adapter.TrySetIPv4DnsServers(new[] { normalizedDns }))
                {
                    error = "Failed to set IPv4 DNS server.";
                    return false;
                }
            }

            return true;
        }

        private void BindPresetList()
        {
            _presetListBox!.BeginUpdate();
            _presetListBox.Items.Clear();
            foreach (var preset in _presets)
            {
                _presetListBox.Items.Add(preset.Name);
            }

            _presetListBox.EndUpdate();
            BindSelectedPresetDetails();
        }

        private void BindSelectedPresetDetails()
        {
            _presetPropertyListView!.BeginUpdate();
            _presetPropertyListView.Items.Clear();

            var selected = GetSelectedPreset();
            if (selected is not null)
            {
                foreach (var pair in TpfPresetFormatter.ToProperties(selected))
                {
                    _presetPropertyListView.Items.Add(new ListViewItem(new[] { pair.Key, pair.Value }));
                }
            }

            _presetPropertyListView.EndUpdate();
        }

        private TpfPreset? GetSelectedPreset()
        {
            var index = _presetListBox!.SelectedIndex;
            if (index < 0 || index >= _presets.Count)
            {
                return null;
            }

            return _presets[index];
        }

        private static TpfPreset ClonePreset(TpfPreset preset) => new TpfPreset
        {
            Name = preset.Name,
            MacMode = preset.MacMode,
            CustomMac = preset.CustomMac,
            Ipv4 = preset.Ipv4 is null
                    ? null
                    : new TpfIpv4Settings
                    {
                        Enabled = preset.Ipv4.Enabled,
                        IsStatic = preset.Ipv4.IsStatic,
                        Address = preset.Ipv4.Address,
                        SubnetMask = preset.Ipv4.SubnetMask,
                        GatewayEnabled = preset.Ipv4.GatewayEnabled,
                        DefaultGateway = preset.Ipv4.DefaultGateway,
                        GatewayMetric = preset.Ipv4.GatewayMetric,
                        DnsEnabled = preset.Ipv4.DnsEnabled,
                        PrimaryDnsServer = preset.Ipv4.PrimaryDnsServer
                    }
        };

        private bool IsDuplicatePresetName(string presetName, int excludeIndex = -1)
        {
            var normalizedName = (presetName ?? string.Empty).Trim();
            for (var i = 0; i < _presets.Count; i++)
            {
                if (i == excludeIndex)
                {
                    continue;
                }

                if (string.Equals((_presets[i].Name ?? string.Empty).Trim(), normalizedName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void LoadPresetFileIfExists(string? path, bool mustExist = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (mustExist)
                {
                    MessageBox.Show("Preset file path is empty.", "Open Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _currentPresetFilePath = path;
                    _presets.Clear();
                    BindPresetList();
                }
                return;
            }

            if (!System.IO.File.Exists(path))
            {
                if (mustExist)
                {
                    MessageBox.Show($"Preset file not found: {path}", "Open Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _currentPresetFilePath = path;
                    _presets.Clear();
                    BindPresetList();
                    return;
                }

                _currentPresetFilePath = path;
                var defaultFile = TpfDefaults.CreateDefaultFile();
                _presets.Clear();
                _presets.AddRange(defaultFile.Presets.Select(ClonePreset));
                BindPresetList();

                if (_presets.Count > 0)
                {
                    _presetListBox!.SelectedIndex = defaultFile.SelectedPresetIndex < _presets.Count
                        ? defaultFile.SelectedPresetIndex
                        : 0;
                }

                SavePresetsToCurrentPath();
                MainStatusBar!.Text = $"Created default preset file at {path}.";
                return;
            }

            try
            {
                var file = TpfSerializer.Load(path!);
                _presets.Clear();
                _presets.AddRange(file.Presets.Select(ClonePreset));
                _currentPresetFilePath = path;
                BindPresetList();
                MainStatusBar!.Text = $"Loaded {_presets.Count} preset(s) from {path}.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Open Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void SavePresetsToCurrentPath()
        {
            try
            {
                var file = new TpfFile();
                foreach (var preset in _presets)
                {
                    file.Presets.Add(ClonePreset(preset));
                }

                if (_presetListBox!.SelectedIndex >= 0 && _presetListBox.SelectedIndex < _presets.Count)
                {
                    file.SelectedPresetIndex = (byte)_presetListBox.SelectedIndex;
                }

                TpfSerializer.Save(_currentPresetFilePath!, file);
                MainStatusBar!.Text = $"Saved {_presets.Count} preset(s) to {_currentPresetFilePath}.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Save Preset", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private string BuildTextReport()
        {
            var entries = NetworkConnections!.ConvertAll(connection => ToReportEntry(connection));
            return TextNetworkReportBuilder.BuildReport(entries, DateTime.Now, Application.ProductVersion);
        }

        private static NetworkReportEntry ToReportEntry(NetworkConnection connection)
        {
            if (connection is null)
            {
                throw new ArgumentNullException(nameof(connection));
            }

            var ipv4Addresses = new List<NetworkReportIpv4Address>();
            if (connection.Ipv4Addresses is not null)
            {
                foreach (var address in connection.Ipv4Addresses)
                {
                    ipv4Addresses.Add(new NetworkReportIpv4Address
                    {
                        Address = address.Address,
                        SubnetMask = address.SubnetMask
                    });
                }
            }

            return new NetworkReportEntry
            {
                Name = connection.Name,
                Device = connection.Device,
                DeviceManufacturer = connection.DeviceManufacturer,
                HardwareId = connection.HardwareId,
                ConfigId = connection.ConfigId,
                ActiveMac = connection.ActiveMac,
                ActiveVendor = connection.ActiveVendor,
                Speed = connection.Speed,
                Enabled = connection.Enabled,
                IPv4Status = connection.IPv4Status,
                IPv6Status = connection.IPv6Status,
                IsDhcpEnabled = connection.IsDhcpEnabled,
                Ipv4Addresses = ipv4Addresses,
                Ipv4Gateways = connection.Ipv4Gateways ?? Array.Empty<string>(),
                Ipv4DnsServers = connection.Ipv4DnsServers ?? Array.Empty<string>()
            };
        }

        private async Task InitializeNetworkInterfaceCacheAsync()
        {
            try
            {
                var map = await Task.Run(() => NetworkInterface
                        .GetAllNetworkInterfaces()
                        .GroupBy(nic => nic.Id)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase), _refreshCancellation!.Token);

                _networkInterfacesById = new ReadOnlyDictionary<string, NetworkInterface>(map);
            }
            catch
            {
                _networkInterfacesById = new ReadOnlyDictionary<string, NetworkInterface>(new Dictionary<string, NetworkInterface>());
            }
        }

        private async Task LoadVendorsInBackground()
        {
            if (_isVendorListLoading || _isVendorListReady)
            {
                return;
            }

            _isVendorListLoading = true;
            if (!IsDisposed)
            {
                MainStatusBar!.Text = Resources.StatusLoadingVendorList;
            }

            try
            {
                await Task.Run(() => _ = _vm.Count, _vendorRefreshCancellation!.Token);
                if (IsDisposed)
                {
                    return;
                }

                BeginInvoke(new Action(() => {
                    if (IsDisposed)
                    {
                        return;
                    }

                    VendorComboBox!.Enabled = true;
                    _isVendorListReady = true;
                    UpdateSelectionState();

                    if (MainStatusBar!.Text == Resources.StatusLoadingVendorList)
                    {
                        MainStatusBar.Text = Resources.StatusReady;
                    }
                }));
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    BeginInvoke(new Action(() => {
                        if (IsDisposed)
                        {
                            return;
                        }

                        MainStatusBar!.Text = Resources.StatusVendorListFailed;
                        _ = MessageBox.Show(ex.Message, Resources.VendorListFailed_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }));
                }
            }
            finally
            {
                _isVendorListLoading = false;
            }
        }

        private async Task EnsureVendorComboDataSourceAsync()
        {
            if (!_isVendorListReady || _isVendorComboLoading || IsDisposed)
            {
                return;
            }

            _isVendorComboLoading = true;
            var existingStatus = MainStatusBar!.Text;
            MainStatusBar.Text = Resources.StatusPreparingVendorList;

            try
            {
                _vendorComboItems ??= await Task.Run(() => _vm
                        .OrderBy(v => v.Oui, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(v => v.VendorName, StringComparer.Ordinal)
                        .ToList(), _vendorRefreshCancellation!.Token);

                if (IsDisposed)
                {
                    return;
                }

                if (VendorComboBox!.Items.Count == 0)
                {
                    VendorComboBox.BeginUpdate();
                    try
                    {
                        VendorComboBox.Items.Clear();
                        VendorComboBox.Items.AddRange(_vendorComboItems.Cast<object>().ToArray());
                    }
                    finally
                    {
                        VendorComboBox.EndUpdate();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _ = MessageBox.Show(ex.Message, Resources.VendorListFailed_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                if (!IsDisposed && MainStatusBar.Text == Resources.StatusPreparingVendorList)
                {
                    MainStatusBar.Text = string.IsNullOrWhiteSpace(existingStatus) ? Resources.StatusReady : existingStatus;
                }

                _isVendorComboLoading = false;
            }
        }

        private async Task AppendNextVendorBatchAsync()
        {
            if (_isAppendingVendorBatch || _vendorComboItems is null || _vendorComboLoadedCount >= _vendorComboItems.Count || IsDisposed)
            {
                return;
            }

            _isAppendingVendorBatch = true;
            try
            {
                var startIndex = _vendorComboLoadedCount;
                var batch = await Task.Run(() => _vendorComboItems
                    .Skip(startIndex)
                    .Take(vendorComboBatchSize)
                    .ToArray(), _vendorRefreshCancellation!.Token);
                if (batch.Length == 0)
                {
                    return;
                }

                VendorComboBox!.BeginUpdate();
                try
                {
                    VendorComboBox.Items.AddRange(batch.Cast<object>().ToArray());
                }
                finally
                {
                    VendorComboBox.EndUpdate();
                }

                _vendorComboLoadedCount += batch.Length;
                await Task.Yield();
            }
            finally
            {
                _isAppendingVendorBatch = false;
            }
        }

        private async Task TryLoadNextVendorBatchIfNeededAsync()
        {
            if (!VendorComboBox!.DroppedDown || _vendorComboItems is null || _vendorComboLoadedCount >= _vendorComboItems.Count)
            {
                return;
            }

            var selectedIndex = VendorComboBox.SelectedIndex;
            if (selectedIndex < 0)
            {
                return;
            }

            var thresholdIndex = VendorComboBox.Items.Count - vendorComboLoadAheadThreshold;
            if (selectedIndex >= thresholdIndex)
            {
                await AppendNextVendorBatchAsync();
            }
        }

        private void ResetVendorComboData(string? preserveText = null)
        {
            _vendorComboItems = null;
            _vendorComboLoadedCount = 0;
            _isAppendingVendorBatch = false;
            VendorComboBox!.BeginUpdate();
            try
            {
                VendorComboBox.DataSource = null;
                VendorComboBox.Items.Clear();
                VendorComboBox.SelectedItem = null;
                if (!string.IsNullOrWhiteSpace(preserveText))
                {
                    VendorComboBox.Text = preserveText;
                }
            }
            finally
            {
                VendorComboBox.EndUpdate();
            }
        }

        private void PopulateIpv4AddressRows(IEnumerable<AdapterIpv4Address> addresses)
        {
            Ipv4AddressListView!.BeginUpdate();
            Ipv4AddressListView.Items.Clear();

            foreach (var entry in addresses)
            {
                Ipv4AddressListView.Items.Add(new ListViewItem(new[] { entry.Address, entry.SubnetMask }));
            }

            if (Ipv4AddressListView.Items.Count == 0)
            {
                Ipv4AddressListView.Items.Add(new ListViewItem(new[] { Resources.FallbackNoIpv4Address, string.Empty }));
            }

            Ipv4AddressListView.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            Ipv4AddressListView.EndUpdate();
        }

        private void PopulateIpv6AddressRows(IEnumerable<AdapterIpv6Address> addresses)
        {
            Ipv6AddressListView!.BeginUpdate();
            Ipv6AddressListView.Items.Clear();

            foreach (var entry in addresses)
            {
                Ipv6AddressListView.Items.Add(new ListViewItem(new[] { entry.Address, entry.PrefixLength.ToString() }));
            }

            if (Ipv6AddressListView.Items.Count == 0)
            {
                Ipv6AddressListView.Items.Add(new ListViewItem(new[] { Resources.FallbackNoIpv6Address, string.Empty }));
            }

            Ipv6AddressListView.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            Ipv6AddressListView.EndUpdate();
        }

        private Task RunAdapterOperationAsync(Func<Task> operation)
        {
            if (_isRefreshing || !_gridBindingValid)
            {
                return Task.CompletedTask;
            }

            return _adapterOperations.RunAsync(async () => {
                UpdateSelectionState();
                await operation();
            }, async refreshPending => {
                if (!IsDisposed && !Disposing)
                {
                    if (refreshPending)
                    {
                        await RefreshConnectionsBackground();
                    }
                    else
                    {
                        UpdateSelectionState();
                    }
                }
            });
        }

        private async Task RefreshConnectionsBackground(bool clearListWhileLoading = false)
        {
            if (_adapterOperations.DeferRefresh())
            {
                return;
            }

            if (_isRefreshing)
            {
                return;
            }

            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _refreshCancellation = new CancellationTokenSource();
            var cancellationToken = _refreshCancellation.Token;
            var selectedConfigId = _selected?.ConfigId;

            try
            {
                SetLoadingState(true, clearListWhileLoading);
                var physicalOnly = !ShowAllAdaptersItem!.Checked;
                var showSpeedInKBytesPerSec = ShowSpeedInKBytesPerSecItem!.Checked;
                var updatedConnections = await Task.Run(() => {
                    cancellationToken.ThrowIfCancellationRequested();

                    var adapters = NetworkAdapterFactory
                        .GetNetworkAdapters(_vm, physicalOnly)
                        .OrderByDescending(adapter => adapter.Enabled)
                        .ThenBy(adapter => adapter.Name, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                    cancellationToken.ThrowIfCancellationRequested();

                    return adapters.ConvertAll(adapter => new NetworkConnection(adapter, showSpeedInKBytesPerSec, _adminService));
                }, cancellationToken);

                if (cancellationToken.IsCancellationRequested || IsDisposed)
                {
                    DisposeConnections(updatedConnections);
                    return;
                }

                RunOnUiThread(() => {
                    if (IsDisposed)
                    {
                        DisposeConnections(updatedConnections);
                        return;
                    }

                    var retainedDisabledConnections = GetRetainedDisabledConnections(updatedConnections, physicalOnly);
                    if (retainedDisabledConnections.Count > 0)
                    {
                        updatedConnections.AddRange(retainedDisabledConnections);
                        updatedConnections = updatedConnections
                            .OrderByDescending(connection => connection.Enabled)
                            .ThenBy(connection => connection.Name, StringComparer.CurrentCultureIgnoreCase)
                            .ToList();
                    }

                    ReplaceConnections(updatedConnections, retainedDisabledConnections, selectedConfigId);
                    ConnectionsGrid!.AutoResizeColumns();
                    RestoreSelection(selectedConfigId);
                    MainStatusBar!.Text = $"Loaded {NetworkConnections!.Count} adapters.";
                });
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed)
                {
                    MainStatusBar!.Text = Resources.StatusAdapterLoadCancelled;
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    MainStatusBar!.Text = Resources.StatusFailedLoadAdapters;
                    _ = MessageBox.Show(ex.Message, Resources.AdapterDiscoveryFailed_Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    RunOnUiThread(() => {
                        if (!IsDisposed)
                        {
                            if (!_gridBindingValid)
                            {
                                _selected = null;
                            }
                            else
                            {
                                _selected = ConnectionsGrid!.SelectedObject as NetworkConnection;
                            }
                            BindSelection();
                            SetLoadingState(false, false);
                        }
                    });
                }
            }
        }

        private void ReplaceConnections(List<NetworkConnection> replacement, List<NetworkConnection> retained, string? selectedConfigId)
        {
            var grid = ConnectionsGrid!;
            grid.BeginUpdate();
            try
            {
                ReplaceBoundModels(ref _gridBindingValid, NetworkConnections, replacement, retained,
                    _unreleasedConnections, source => grid.DataSource = source,
                    source => NetworkConnections = source);
            }
            catch
            {
                _selected = null;
                if (_gridBindingValid)
                {
                    RestoreSelection(selectedConfigId);
                }
                throw;
            }
            finally
            {
                grid.EndUpdate();
            }
        }

        // Binding can fail after changing the control's data source. Retain ownership
        // until a successful binding establishes which models are no longer in use.
        internal static void ReplaceBoundModels<T>(ref bool bindingValid, List<T>? previous,
            List<T> replacement, List<T> retained, List<T> unreleased,
            Action<List<T>> bind, Action<List<T>> commit) where T : class, IDisposable
        {
            bindingValid = false;
            try
            {
                bind(replacement);
            }
            catch
            {
                try
                {
                    bind(previous ?? new List<T>());
                    bindingValid = true;
                }
                finally
                {
                    foreach (var model in replacement)
                    {
                        if (retained.Contains(model))
                        {
                            continue;
                        }

                        if (bindingValid)
                        {
                            model.Dispose();
                        }
                        else
                        {
                            unreleased.Add(model);
                        }
                    }
                }
                throw;
            }

            commit(replacement);
            bindingValid = true;
            if (previous is not null)
            {
                foreach (var model in previous.Where(model => !retained.Contains(model)))
                {
                    model.Dispose();
                }
            }

            foreach (var model in unreleased)
            {
                model.Dispose();
            }
            unreleased.Clear();
        }

        private void SetLoadingState(bool isLoading, bool clearListWhileLoading)
        {
            _isRefreshing = isLoading;
            RefreshItem!.Enabled = !isLoading;
            ConnectionsGrid!.Enabled = !isLoading && _gridBindingValid;
            if (isLoading)
            {
                _loadingPanel!.Visible = true;
                _loadingProgressBar!.Value = _loadingProgressBar.Minimum;
                if (_loadingProgressTimer?.Enabled == false)
                {
                    _loadingProgressTimer.Start();
                }

                if (clearListWhileLoading)
                {
                    ConnectionsGrid.EmptyListMsg = Resources.StatusLoadingAdapters;
                    ConnectionsGrid.DataSource = Array.Empty<NetworkConnection>();
                    _selected = null;
                    BindSelection();
                }
            }
            else
            {
                _loadingPanel!.Visible = false;
                if (_loadingProgressTimer?.Enabled == true)
                {
                    _loadingProgressTimer.Stop();
                }
                _loadingProgressBar!.Value = _loadingProgressBar.Minimum;
                ConnectionsGrid.EmptyListMsg = Resources.StatusNoAdaptersLoaded;
            }

            UpdateSelectionState();
        }

        private void RestoreSelection(string? selectedConfigId)
        {
            if (string.IsNullOrWhiteSpace(selectedConfigId) || NetworkConnections is null || NetworkConnections.Count == 0)
            {
                ConnectionsGrid!.SelectedItem = ConnectionsGrid.GetItem(0);
                _selected = ConnectionsGrid.SelectedItem?.RowObject as NetworkConnection;
                return;
            }

            foreach (OLVListItem item in ConnectionsGrid!.Items)
            {
                if (item.RowObject is not NetworkConnection row)
                {
                    continue;
                }

                if (string.Equals(row.ConfigId, selectedConfigId, StringComparison.OrdinalIgnoreCase))
                {
                    ConnectionsGrid.SelectedItem = item;
                    _selected = row;
                    return;
                }
            }

            ConnectionsGrid.SelectedItem = ConnectionsGrid.GetItem(0);
            _selected = ConnectionsGrid.SelectedItem?.RowObject as NetworkConnection;
        }

        private void RunOnUiThread(Action? action)
        {
            if (IsDisposed || action is null)
            {
                return;
            }

            if (InvokeRequired)
            {
                BeginInvoke(action);
                return;
            }

            action();
        }

        private void UpdateSelectionState()
        {
            var hasSelection = _selected is not null;
            var enableActions = hasSelection && !_isRefreshing && !_adapterOperations.IsActive && _gridBindingValid && ReferenceEquals(_selected, ConnectionsGrid?.SelectedObject);

            RefreshItem!.Enabled = !_isRefreshing && !_adapterOperations.IsActive;
            ShowAllAdaptersItem!.Enabled = !_isRefreshing && !_adapterOperations.IsActive;
            ChangeMacButton!.Enabled = enableActions;
            RestoreMacButton!.Enabled = enableActions;
            RandomMacButton!.Enabled = enableActions && _isVendorListReady;
            DhcpEnabledItem!.Enabled = enableActions;
            DhcpRenewIpItem!.Enabled = enableActions && _selected?.IsDhcpEnabled == true;
            DhcpReleaseIpItem!.Enabled = enableActions && _selected?.IsDhcpEnabled == true;
            DeleteItem!.Enabled = enableActions;
            ToggleAdapterEnabledItem!.Enabled = enableActions;
            _presetApplyButton?.Enabled = enableActions;
            ToggleAdapterEnabledItem.Text = !hasSelection || ConnectionsGrid?.SelectedObject is not NetworkConnection selectedConnection || selectedConnection.Enabled ? Resources.ToggleDisableAdapter : Resources.ToggleEnableAdapter;
        }

        private List<NetworkConnection> GetRetainedDisabledConnections(IReadOnlyCollection<NetworkConnection> refreshedConnections, bool physicalOnly)
        {
            if (NetworkConnections is null || NetworkConnections.Count == 0)
            {
                return new List<NetworkConnection>();
            }

            var refreshedConfigIds = new HashSet<string>(
                refreshedConnections.Select(connection => connection.ConfigId),
                StringComparer.OrdinalIgnoreCase);

            var retainedConnections = NetworkConnections
                .Where(connection => !connection.Enabled
                                  && !refreshedConfigIds.Contains(connection.ConfigId)
                                  && (!physicalOnly || connection.Adapter.IsPhysicalAdapter))
                .ToList();

            if (retainedConnections.Count > 0)
            {
                Diagnostics.Info(
                    "adapter_discovery_retained_disabled",
                    ("retainedCount", retainedConnections.Count),
                    ("retainedAdapters", string.Join(", ", retainedConnections.Select(connection => $"{connection.Name}[{connection.ConfigId}]"))));
            }

            return retainedConnections;
        }

        private async Task ToggleAdapterEnabledAsync(NetworkConnection connection)
        {
            if (_isRefreshing || !_gridBindingValid || connection is null)
            {
                return;
            }

            var shouldEnable = !connection.Enabled;
            var selectedAdapterName = connection.Name;
            var targetState = shouldEnable ? "enable" : "disable";
            Diagnostics.Info("adapter_toggle_requested", (adapterLogSource, selectedAdapterName), (targetStateLogSource, targetState));

            var approvalResult = MessageBox.Show(
                $"Are you sure you want to {targetState} '{selectedAdapterName}'?",
                Resources.ConfirmAdapterStateChange_Title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (approvalResult != DialogResult.Yes)
            {
                MainStatusBar!.Text = $"Adapter {targetState} canceled for {selectedAdapterName}.";
                Diagnostics.Info("adapter_toggle_cancelled", (adapterLogSource, selectedAdapterName), (targetStateLogSource, targetState));
                return;
            }

            MainStatusBar!.Text = $"{(shouldEnable ? "Enabling" : "Disabling")} {selectedAdapterName}...";

            var operationResult = await Task.Run(() => connection.TrySetEnabled(shouldEnable), _refreshCancellation!.Token);
            if (IsDisposed || Disposing)
            {
                return;
            }

            if (operationResult.IsSuccess)
            {
                MainStatusBar.Text = $"{(shouldEnable ? "Enabled" : "Disabled")} {selectedAdapterName}.";
                Diagnostics.Info("adapter_toggle_succeeded", (adapterLogSource, selectedAdapterName), (targetStateLogSource, targetState));
                if (!_isRefreshing && _gridBindingValid)
                {
                    _selected = ConnectionsGrid!.SelectedObject as NetworkConnection;
                    UpdateSelectionState();
                    ConnectionsGrid.RefreshObject(connection);
                }
                _ = RefreshConnectionsBackground();
                return;
            }

            MainStatusBar.Text = $"Failed to {targetState} {selectedAdapterName}.";
            Diagnostics.Warning(
                "adapter_toggle_failed",
                operationResult.Message,
                (adapterLogSource, selectedAdapterName),
                (targetStateLogSource, targetState),
                ("operationCode", operationResult.Code.ToString()));
            _ = MessageBox.Show(
                $"{operationResult.Message} (Code: {operationResult.Code})",
                Resources.AdapterStateChangeFailed_Title,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            ConnectionsGrid!.RefreshObject(connection);
        }

        private static string FormatBitsPerSecond(long bitsPerSecond)
        {
            if (bitsPerSecond >= 1000000000)
            {
                return $"{bitsPerSecond / 1000000000f:F2} Gbps";
            }

            if (bitsPerSecond >= 1000000)
            {
                return $"{bitsPerSecond / 1000000f:F2} Mbps";
            }

            if (bitsPerSecond >= 1000)
            {
                return $"{bitsPerSecond / 1000f:F2} Kbps";
            }

            return $"{bitsPerSecond} bps";
        }

        private static string FormatDataSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            var unitIndex = 0;

            while (value >= 1024d && unitIndex < units.Length - 1)
            {
                value /= 1024d;
                unitIndex++;
            }

            return $"{value:F2} {units[unitIndex]}";
        }

        private bool IsPerformanceTabVisible() => InfoTabs!.SelectedTab == InformationPage;

        private void DrawSampleSeries(Graphics graphics, double[] samples, double maxSample, Color color)
        {
            if (samples.Length < 2 || _performanceGraphPanel!.Width < 2 || _performanceGraphPanel.Height < 2)
            {
                return;
            }

            var step = (_performanceGraphPanel.Width - 1f) / (performanceSampleCapacity - 1f);

            using var pen = new Pen(color, 1f);
            for (var i = 1; i < samples.Length; i++)
            {
                var x1 = (i - 1) * step;
                var x2 = i * step;
                var y1 = _performanceGraphPanel.Height - 1f - (float)(samples[i - 1] / maxSample * (_performanceGraphPanel.Height - 1f));
                var y2 = _performanceGraphPanel.Height - 1f - (float)(samples[i] / maxSample * (_performanceGraphPanel.Height - 1f));
                graphics.DrawLine(pen, x1, y1, x2, y2);
            }
        }

        private void PerformanceGraphPanel_Paint(object sender, PaintEventArgs e)
        {
            var maxSample = 1d;

            lock (_performanceBufferSync)
            {
                var startFillIndex = performanceSampleCapacity - _sampleCount;
                if (startFillIndex > 0)
                {
                    Array.Clear(_receivedPaintBuffer, 0, startFillIndex);
                    Array.Clear(_sentPaintBuffer, 0, startFillIndex);
                }

                var start = (_sampleWriteIndex - _sampleCount + performanceSampleCapacity) % performanceSampleCapacity;
                for (var i = 0; i < _sampleCount; i++)
                {
                    var sourceIndex = (start + i) % performanceSampleCapacity;
                    var targetIndex = performanceSampleCapacity - _sampleCount + i;
                    var receivedValue = _receivedSamples[sourceIndex].Value;
                    var sentValue = _sentSamples[sourceIndex].Value;
                    _receivedPaintBuffer[targetIndex] = receivedValue;
                    _sentPaintBuffer[targetIndex] = sentValue;

                    if (receivedValue > maxSample)
                    {
                        maxSample = receivedValue;
                    }

                    if (sentValue > maxSample)
                    {
                        maxSample = sentValue;
                    }
                }
            }

            e.Graphics.Clear(Color.White);
            DrawSampleSeries(e.Graphics, _receivedPaintBuffer, maxSample, Color.Red);
            DrawSampleSeries(e.Graphics, _sentPaintBuffer, maxSample, Color.Green);
        }

        private void PerformanceTimer_Tick(object? sender, EventArgs e)
        {
            var networkInterface = _selectedNetworkInterface;

            if (networkInterface is null
                || !IsPerformanceTabVisible()
                || networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                StopPerformanceMonitoring();
                return;
            }

            try
            {
                var stats = networkInterface.GetIPv4Statistics();
                ProcessPerformanceSample(stats.BytesReceived, stats.BytesSent);
            }
            catch (NetworkInformationException)
            {
                StopPerformanceMonitoring();
            }
        }

        private void ProcessPerformanceSample(long receivedBytes, long sentBytes)
        {
            var timestamp = Stopwatch.GetTimestamp();

            if (!_previousReceivedBytes.HasValue
                || !_previousSentBytes.HasValue
                || _previousPerformanceTimestamp == 0)
            {
                SetPerformanceBaseline(receivedBytes, sentBytes, timestamp);
                return;
            }

            if (receivedBytes < _previousReceivedBytes.Value
                || sentBytes < _previousSentBytes.Value)
            {
                SetPerformanceBaseline(receivedBytes, sentBytes, timestamp);
                return;
            }

            var elapsedSeconds = (timestamp - _previousPerformanceTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds <= 0)
            {
                return;
            }

            var receivedDelta = receivedBytes - _previousReceivedBytes.Value;
            var sentDelta = sentBytes - _previousSentBytes.Value;
            var receivedBitsPerSecond = (long)(receivedDelta * 8d / elapsedSeconds);
            var sentBitsPerSecond = (long)(sentDelta * 8d / elapsedSeconds);

            SetPerformanceBaseline(receivedBytes, sentBytes, timestamp);

            _peakReceivedBitsPerSecond = Math.Max(_peakReceivedBitsPerSecond, receivedBitsPerSecond);
            _peakSentBitsPerSecond = Math.Max(_peakSentBitsPerSecond, sentBitsPerSecond);

            AddPerformanceSample(receivedBitsPerSecond, sentBitsPerSecond);
            UpdatePerformanceDisplay(receivedBytes, sentBytes, receivedBitsPerSecond, sentBitsPerSecond);
        }

        private void SetPerformanceBaseline(long receivedBytes, long sentBytes, long timestamp)
        {
            _previousReceivedBytes = receivedBytes;
            _previousSentBytes = sentBytes;
            _previousPerformanceTimestamp = timestamp;
        }

        private void AddPerformanceSample(long receivedBitsPerSecond, long sentBitsPerSecond)
        {
            lock (_performanceBufferSync)
            {
                _receivedSamples[_sampleWriteIndex] = new PerformanceSample(receivedBitsPerSecond);
                _sentSamples[_sampleWriteIndex] = new PerformanceSample(sentBitsPerSecond);
                _sampleWriteIndex = (_sampleWriteIndex + 1) % performanceSampleCapacity;
                _sampleCount = Math.Min(_sampleCount + 1, performanceSampleCapacity);
            }
        }

        private void UpdatePerformanceDisplay(long receivedBytes, long sentBytes, long receivedBitsPerSecond, long sentBitsPerSecond)
        {
            _performanceReceivedLabel!.Text = $"Received: {FormatDataSize(receivedBytes)}";
            _performanceReceivedSpeedLabel!.Text = $"-Speed  : {FormatBitsPerSecond(receivedBitsPerSecond)} (Peak {FormatBitsPerSecond(_peakReceivedBitsPerSecond)})";
            _performanceSentLabel!.Text = $"Sent    : {FormatDataSize(sentBytes)}";
            _performanceSentSpeedLabel!.Text = $"-Speed  : {FormatBitsPerSecond(sentBitsPerSecond)} (Peak {FormatBitsPerSecond(_peakSentBitsPerSecond)})";
            _performanceGraphPanel!.Invalidate();
        }

        private void RestartPerformanceMonitoring(string networkConfigId)
        {
            var shouldResetPerformanceState = !string.Equals(_performanceHistoryConfigId, networkConfigId, StringComparison.OrdinalIgnoreCase);
            StopPerformanceMonitoring(resetPerformanceState: shouldResetPerformanceState);

            if (shouldResetPerformanceState)
            {
                _performanceReceivedLabel!.Text = Resources.PerfReceivedResolving;
                _performanceReceivedSpeedLabel!.Text = Resources.PerfSpeedWaiting;
                _performanceSentLabel!.Text = Resources.PerfSentResolving;
                _performanceSentSpeedLabel!.Text = Resources.PerfSpeedWaiting;
                ResetPerformanceBuffers();
                _performanceGraphPanel!.Invalidate();
            }

            _networkInterfacesById.TryGetValue(networkConfigId, out var resolvedInterface);

            if (IsDisposed || !IsPerformanceTabVisible() || _selected is null || _selected.ConfigId != networkConfigId)
            {
                return;
            }

            _selectedNetworkInterface = resolvedInterface;
            if (resolvedInterface is null)
            {
                _performanceHistoryConfigId = null;
                _performanceReceivedLabel!.Text = Resources.PerfReceivedUnavailable;
                _performanceReceivedSpeedLabel!.Text = Resources.PerfSpeedUnavailable;
                _performanceSentLabel!.Text = Resources.PerfSentUnavailable;
                _performanceSentSpeedLabel!.Text = Resources.PerfSpeedUnavailable;
                return;
            }

            ResetPerformanceSamplingState();
            _performanceHistoryConfigId = networkConfigId;
            _performanceReceivedLabel!.Text = Resources.PerfReceivedWaiting;
            _performanceReceivedSpeedLabel!.Text = Resources.PerfSpeedWaiting;
            _performanceSentLabel!.Text = Resources.PerfSentWaiting;
            _performanceSentSpeedLabel!.Text = Resources.PerfSpeedWaiting;

            _performanceTimer.Start();
        }

        private void StopPerformanceMonitoring(bool resetPerformanceState = true)
        {
            _performanceTimer.Stop();
            _selectedNetworkInterface = null;
            ResetPerformanceSamplingState();

            if (!resetPerformanceState)
            {
                return;
            }

            _performanceHistoryConfigId = null;
            ResetPerformanceBuffers();
            _performanceReceivedLabel!.Text = Resources.PerfReceivedZero;
            _performanceReceivedSpeedLabel!.Text = Resources.PerfSpeedZero;
            _performanceSentLabel!.Text = Resources.PerfSentZero;
            _performanceSentSpeedLabel!.Text = Resources.PerfSpeedZero;
            _performanceGraphPanel!.Invalidate();
        }

        private void ResetPerformanceSamplingState()
        {
            _previousReceivedBytes = null;
            _previousSentBytes = null;
            _peakReceivedBitsPerSecond = 0;
            _peakSentBitsPerSecond = 0;
            _previousPerformanceTimestamp = 0;
        }

        private void ResetPerformanceBuffers()
        {
            lock (_performanceBufferSync)
            {
                Array.Clear(_receivedSamples, 0, _receivedSamples.Length);
                Array.Clear(_sentSamples, 0, _sentSamples.Length);
                _sampleWriteIndex = 0;
                _sampleCount = 0;
            }
        }

        #endregion Private Methods
    }
}