using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace RevitBatchLocalOpen
{
    public partial class BatchWindow : Window
    {
        private readonly string version;
        private readonly string username;
        private readonly Func<IList<string>> readServerHosts;
        private readonly Func<string> pickRevitModel;
        private string lastWindowsFolder;
        private string lastServerFolder;
        private CancellationTokenSource loading;

        internal BatchWindow(string version, string username, Func<IList<string>> readServerHosts, Func<string> pickRevitModel,
            bool inspectOwners = false)
        {
            InitializeComponent();
            this.version = version;
            this.username = username;
            this.readServerHosts = readServerHosts;
            this.pickRevitModel = pickRevitModel;
            LocalFolder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitBatchLocalOpen", version);
            WorksetOptions.ItemsSource = new[]
            {
                new KeyValuePair<WorksetMode, string>(WorksetMode.CloseAll, "Закрыть все пользовательские"),
                new KeyValuePair<WorksetMode, string>(WorksetMode.OpenAll, "Открыть все пользовательские"),
                new KeyValuePair<WorksetMode, string>(WorksetMode.LastViewed, "По последнему сохранённому состоянию")
            };
            WorksetOptions.SelectedValue = WorksetMode.CloseAll;
            if (inspectOwners)
            {
                Title = "Владельцы рабочих наборов и сведений о проекте";
                SourceHeading.Text = "Модели и папки для проверки владельцев";
                StartButton.Content = "Показать владельцев";
                OpenSettings.Visibility = Visibility.Collapsed;
                ProjectInfoOwners.Visibility = Visibility.Visible;
            }
            Loaded += (sender, args) => ModelPaths.Focus();
            Closed += (sender, args) => loading?.Cancel();
        }

        internal SourceList Sources { get; private set; }
        internal string LocalRoot { get; private set; }
        internal WorksetMode Worksets { get; private set; }
        internal bool OpenTransmittedCopies => TransmittedCopies.IsChecked == true;
        internal bool OpenWithAudit => AuditModels.IsChecked == true;
        internal bool CheckProjectInfoOwners => ProjectInfoOwners.IsChecked == true;

        private void BrowseFiles(object sender, RoutedEventArgs args)
        {
            var browser = new OpenFileDialog
            {
                Title = "Выберите модели Revit",
                Filter = "Модели Revit (*.rvt)|*.rvt",
                InitialDirectory = lastWindowsFolder ?? string.Empty,
                Multiselect = true
            };
            if (browser.ShowDialog(this) != true)
                return;
            lastWindowsFolder = Path.GetDirectoryName(browser.FileName);
            AddSources(browser.FileNames);
        }

        private void BrowseSourceFolder(object sender, RoutedEventArgs args)
        {
            string folder = PickFolder(this, "Выберите папку с моделями RVT", lastWindowsFolder, false);
            if (folder == null)
                return;
            lastWindowsFolder = folder;
            AddSources(new[] { folder });
        }

        private void BrowseLocalFolder(object sender, RoutedEventArgs args)
        {
            string initial;
            try
            {
                initial = ModelSources.GetLocalRoot(LocalFolder.Text.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is IOException ||
                ex is NotSupportedException)
            {
                initial = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }

            string folder = PickFolder(this, "Выберите папку для новых локальных копий", initial, true);
            if (folder != null)
            {
                try
                {
                    LocalFolder.Text = ModelSources.GetLocalRoot(folder);
                    Status.Text = string.Empty;
                }
                catch (FormatException ex)
                {
                    Status.Text = ex.Message;
                }
            }
        }

        internal static string PickFolder(Window owner, string description, string initialFolder, bool allowNewFolder)
        {
            using (var browser = new Forms.FolderBrowserDialog
            {
                Description = description,
                SelectedPath = initialFolder ?? string.Empty,
                ShowNewFolderButton = allowNewFolder
            })
            {
                return browser.ShowDialog(new WinFormsOwner(new WindowInteropHelper(owner).Handle)) == Forms.DialogResult.OK
                    ? browser.SelectedPath
                    : null;
            }
        }

        private void BrowseServer(object sender, RoutedEventArgs args)
        {
            try
            {
                var browser = new ServerBrowserWindow(readServerHosts(), lastServerFolder,
                    (folder, token) => ModelSources.ReadServerFolderAsync(folder, version, username, token))
                {
                    Owner = this
                };
                if (browser.ShowDialog() != true)
                    return;
                lastServerFolder = browser.CurrentFolder;
                AddSources(browser.SelectedModels);
            }
            catch (Exception ex)
            {
                Status.Text = "Не удалось открыть список серверов Revit. Используйте «Штатное окно Revit…». " + ex.Message;
            }
        }

        private void BrowseNativeRevit(object sender, RoutedEventArgs args)
        {
            SetInputsEnabled(false);
            try
            {
                string path = pickRevitModel();
                if (path != null)
                    AddSources(new[] { path });
            }
            catch (Exception ex)
            {
                Status.Text = "Не удалось выбрать модель в окне Revit. " + ex.Message;
            }
            finally
            {
                SetInputsEnabled(true);
            }
        }

        internal void AddSources(IEnumerable<string> paths)
        {
            string[] existing = ModelSources.ReadLines(ModelPaths.Text);
            var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            string[] added = paths.Where(seen.Add).ToArray();
            if (added.Length == 0)
            {
                Status.Text = "Выбранные пути уже есть в списке.";
                return;
            }
            ModelPaths.Text = string.Join(Environment.NewLine, existing.Concat(added));
            ModelPaths.ScrollToEnd();
            Status.Text = string.Empty;
        }

        private async void Start(object sender, RoutedEventArgs args)
        {
            string[] inputs = ModelSources.ReadLines(ModelPaths.Text);
            if (inputs.Length == 0)
            {
                Status.Text = "Добавьте хотя бы один путь к модели или папке.";
                return;
            }

            string output = LocalFolder.Text.Trim().Trim('"');
            WorksetMode worksets = (WorksetMode)WorksetOptions.SelectedValue;
            SetInputsEnabled(false);
            Status.Text = "Чтение списка моделей…";
            loading = new CancellationTokenSource();
            CancellationToken token = loading.Token;
            try
            {
                SourceList sources = await Task.Run(() => ModelSources.ResolveAsync(inputs, version, username, token), token);
                if (token.IsCancellationRequested)
                    return;
                if (sources.Models.Count == 0)
                {
                    Status.Text = string.Join(Environment.NewLine, sources.Issues);
                    return;
                }

                LocalRoot = output;
                Worksets = worksets;
                Sources = sources;
                DialogResult = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Status.Text = ex.Message;
            }
            finally
            {
                loading.Dispose();
                loading = null;
                if (!token.IsCancellationRequested)
                    SetInputsEnabled(true);
            }
        }

        private void SetInputsEnabled(bool enabled)
        {
            StartButton.IsEnabled = SourceButtons.IsEnabled = ModelPaths.IsEnabled =
                OpenSettings.IsEnabled = ProjectInfoOwners.IsEnabled = enabled;
        }

        private sealed class WinFormsOwner : Forms.IWin32Window
        {
            internal WinFormsOwner(IntPtr handle) => Handle = handle;

            public IntPtr Handle { get; }
        }
    }

    internal enum WorksetMode
    {
        CloseAll,
        OpenAll,
        LastViewed
    }
}
