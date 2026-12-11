using System.ComponentModel;
using System.Linq;
using System.Windows;

namespace RevitBatchLocalOpen
{
    public partial class BatchSyncWindow : Window
    {
        private readonly SyncModel[] models;
        private readonly int eligibleCount;

        internal BatchSyncWindow(SyncModel[] models, bool compact)
        {
            InitializeComponent();
            this.models = models;
            eligibleCount = models.Count(model => model.CanSynchronize);
            Title = compact ? "Пакетно сжать и синхронизировать" : "Пакетно синхронизировать";
            StartButton.Content = compact ? "Сжать и синхронизировать" : "Синхронизировать";
            ModeDescription.Text = (compact
                ? "Revit запишет изменения в центральные модели и сожмёт их."
                : "Revit запишет изменения в центральные модели.") +
                " Revit освободит рабочие наборы и заимствованные элементы текущего пользователя.";

            Models.ItemsSource = models;
            foreach (SyncModel model in models)
                model.PropertyChanged += SelectionChanged;
            Closed += (sender, args) =>
            {
                foreach (SyncModel model in models)
                    model.PropertyChanged -= SelectionChanged;
            };

            UpdateSelection();
        }

        internal SyncModel[] SelectedModels => models.Where(model => model.IsSelected).ToArray();
        internal bool CloseAfterSync => CloseModels.IsChecked == true;
        internal bool DeleteLocalCopies => DeleteCopies.IsChecked == true;

        private void SelectAll(object sender, RoutedEventArgs args)
        {
            foreach (SyncModel model in models)
                model.IsSelected = true;
        }

        private void ClearSelection(object sender, RoutedEventArgs args)
        {
            foreach (SyncModel model in models)
                model.IsSelected = false;
        }

        private void SelectionChanged(object sender, PropertyChangedEventArgs args) => UpdateSelection();

        private void UpdateSelection()
        {
            int count = models.Count(model => model.IsSelected);
            SelectionStatus.Text = eligibleCount == 0 ? "Нет доступных рабочих копий." : $"Выбрано: {count} из {eligibleCount}";
            StartButton.IsEnabled = ClearButton.IsEnabled = count > 0;
            SelectAllButton.IsEnabled = count < eligibleCount;
        }

        private void Start(object sender, RoutedEventArgs args)
        {
            if (StartButton.IsEnabled)
                DialogResult = true;
        }
    }

    internal sealed class SyncModel : INotifyPropertyChanged
    {
        private bool isSelected;

        internal SyncModel(string title, string localPath, string centralPath, string error)
        {
            Title = title;
            LocalPath = localPath;
            CentralPath = centralPath;
            CanSynchronize = error == null && !string.IsNullOrWhiteSpace(centralPath);
            Details = CanSynchronize ? centralPath : error ?? "Нет адреса центральной модели.";
        }

        public string Title { get; }
        public string LocalPath { get; }
        public string Details { get; }
        public bool CanSynchronize { get; }
        internal string CentralPath { get; }

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                bool selected = value && CanSynchronize;
                if (isSelected == selected)
                    return;
                isSelected = selected;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }
}
