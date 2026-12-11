using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RevitBatchLocalOpen
{
    public partial class ServerBrowserWindow : Window
    {
        private readonly Entry[] servers;
        private readonly Func<string, CancellationToken, Task<ServerFolder>> readFolder;
        private CancellationTokenSource loading;
        private string[] folderModels = Array.Empty<string>();

        internal ServerBrowserWindow(IEnumerable<string> hosts, string initialFolder,
            Func<string, CancellationToken, Task<ServerFolder>> readFolder)
        {
            InitializeComponent();
            this.readFolder = readFolder;
            servers = hosts.Where(host => !string.IsNullOrWhiteSpace(host))
                .Select(host => host.Trim())
                .Where(host => Uri.CheckHostName(host) != UriHostNameType.Unknown)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(host => host, StringComparer.OrdinalIgnoreCase)
                .Select(host => new Entry(ModelSources.NormalizeServer("rsn://" + host), "Сервер"))
                .ToArray();
            ShowServers();
            if (initialFolder != null)
                Loaded += async (sender, args) => await NavigateAsync(initialFolder);
            Closed += (sender, args) => loading?.Cancel();
        }

        internal string CurrentFolder { get; private set; }
        internal string[] SelectedModels { get; private set; }

        private void ShowServers()
        {
            UpdateLocation(null);
            Entries.ItemsSource = servers;
            Status.Text = servers.Length == 0
                ? "В текущей конфигурации Revit нет серверов."
                : "Откройте сервер двойным щелчком или клавишей Enter.";
        }

        private void UpdateLocation(string folder)
        {
            loading?.Cancel();
            CurrentFolder = folder;
            CurrentAddress.Text = folder ?? "Сеть Revit Server";
            UpButton.IsEnabled = folder != null;
            folderModels = Array.Empty<string>();
            Entries.ItemsSource = null;
            UpdateButtons();
        }

        internal async Task NavigateAsync(string folder)
        {
            if (folder == null)
            {
                ShowServers();
                return;
            }

            UpdateLocation(folder);
            Status.Text = "Загрузка папки…";
            var request = new CancellationTokenSource();
            loading = request;
            try
            {
                ServerFolder contents = await readFolder(folder, request.Token);
                if (request.IsCancellationRequested)
                    return;
                folderModels = contents.Models;
                Entries.ItemsSource = contents.Folders.Select(path => new Entry(path, "Папка"))
                    .Concat(folderModels.Select(path => new Entry(path, "Модель RVT", true))).ToArray();
                Status.Text = $"Папок: {contents.Folders.Length}. Моделей RVT: {folderModels.Length}.";
                UpdateButtons();
            }
            catch (Exception ex)
            {
                if (!request.IsCancellationRequested)
                    Status.Text = "Не удалось получить содержимое папки. " + ex.Message +
                        " Для выбора отдельной модели доступно «Штатное окно Revit…» в окне пакета.";
            }
            finally
            {
                if (ReferenceEquals(loading, request))
                    loading = null;
                request.Dispose();
            }
        }

        private async void GoUp(object sender, RoutedEventArgs args)
        {
            if (CurrentFolder == null)
                return;
            int separator = CurrentFolder.LastIndexOf('/');
            await NavigateAsync(separator < "rsn://".Length ? null : CurrentFolder.Substring(0, separator));
        }

        private async void EntryDoubleClick(object sender, MouseButtonEventArgs args)
        {
            if (ItemsControl.ContainerFromElement(Entries, args.OriginalSource as DependencyObject) is ListViewItem item &&
                item.Content is Entry entry)
                await ActivateAsync(entry);
        }

        private async void EntryKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key != Key.Enter || !(Entries.SelectedItem is Entry entry))
                return;
            args.Handled = true;
            if (entry.IsModel)
                AddModels(sender, args);
            else
                await ActivateAsync(entry);
        }

        private Task ActivateAsync(Entry entry)
        {
            if (!entry.IsModel)
                return NavigateAsync(entry.Path);
            Accept(new[] { entry.Path });
            return Task.CompletedTask;
        }

        private void SelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateButtons();

        private void UpdateButtons()
        {
            AddModelsButton.IsEnabled = Entries.SelectedItems.Cast<Entry>().Any(entry => entry.IsModel);
            AddFolderButton.IsEnabled = folderModels.Length != 0;
        }

        private void AddModels(object sender, RoutedEventArgs args) =>
            Accept(Entries.SelectedItems.Cast<Entry>().Where(entry => entry.IsModel).Select(entry => entry.Path).ToArray());

        private void AddFolder(object sender, RoutedEventArgs args) => Accept(folderModels);

        private void Accept(string[] paths)
        {
            if (paths.Length == 0)
                return;
            SelectedModels = paths;
            DialogResult = true;
        }

        private sealed class Entry
        {
            internal Entry(string path, string type, bool isModel = false)
            {
                Path = path;
                Type = type;
                IsModel = isModel;
            }

            internal string Path { get; }
            internal bool IsModel { get; }
            public string Name => ModelSources.FileName(Path);
            public string Type { get; }
        }
    }
}
