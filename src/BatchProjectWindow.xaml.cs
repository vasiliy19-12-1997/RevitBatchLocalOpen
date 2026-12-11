using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;

namespace RevitBatchLocalOpen
{
    public partial class BatchProjectWindow : Window
    {
        private readonly ProjectBatchRow[] rows;
        private readonly bool saveAsCentral;
        private readonly Func<string, bool> isValidSiteName;

        internal BatchProjectWindow(ProjectBatchRow[] rows, bool saveAsCentral, Func<string, bool> isValidSiteName)
        {
            this.rows = rows;
            this.saveAsCentral = saveAsCentral;
            this.isValidSiteName = isValidSiteName;
            InitializeComponent();
            RenameSettings.Visibility = RenameVisibility;
            SaveSettings.Visibility = SaveVisibility;
            Title = saveAsCentral ? "Пакетно сохранить как хранилища" : "Пакетно переименовать площадки";
            StartButton.Content = saveAsCentral ? "Сохранить хранилища" : "Переименовать площадки";
            Instructions.Text = saveAsCentral
                ? "Выберите отсоединённые модели с сохранёнными рабочими наборами. При пустом поле общей папки Revit сохранит каждый RVT в его исходной папке."
                : "Введите одно имя для выбранных площадок. Для каждой модели по умолчанию выбрана активная площадка.";
            Worksets.ItemsSource = new[]
            {
                "Запрашивать при открытии",
                "Все рабочие наборы",
                "Редактируемые",
                "По последнему состоянию"
            };
            Worksets.SelectedIndex = 0;
            Models.ItemsSource = rows;
            int available = rows.Count(row => row.CanSelect);
            SelectionSummary.Text = $"Открыто моделей: {rows.Length} · Доступно для команды: {available}";
            StartButton.IsEnabled = available > 0;
            Loaded += (sender, args) =>
            {
                if (!saveAsCentral)
                    SiteName.Focus();
            };
        }

        public Visibility SaveVisibility => saveAsCentral ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RenameVisibility => saveAsCentral ? Visibility.Collapsed : Visibility.Visible;
        internal string NewSiteName => SiteName.Text.Trim();
        internal bool CompactFile => Compact.IsChecked == true;
        internal bool UpdatePreview => RegeneratePreview.IsChecked == true;
        internal int DefaultWorksetsIndex => Worksets.SelectedIndex;
        internal int MaximumBackups { get; private set; }

        private void SelectAll(object sender, RoutedEventArgs args) => SetSelection(true);
        private void ClearSelection(object sender, RoutedEventArgs args) => SetSelection(false);

        private void SetSelection(bool value)
        {
            foreach (ProjectBatchRow row in rows)
                row.IsSelected = value;
            Status.Text = string.Empty;
        }

        private void BrowseFolder(object sender, RoutedEventArgs args)
        {
            string start = Folder.Text.Trim();
            if (!Directory.Exists(start))
                start = rows.Select(row => row.CurrentFolder).FirstOrDefault(path => !string.IsNullOrEmpty(path));
            string folder = BatchWindow.PickFolder(this, "Выберите папку для новых хранилищ", start, true);
            if (folder != null)
                Folder.Text = folder;
        }

        private void Start(object sender, RoutedEventArgs args)
        {
            ProjectBatchRow[] selected = rows.Where(row => row.IsSelected).ToArray();
            if (selected.Length == 0)
            {
                Status.Text = "Выберите хотя бы одну модель.";
                return;
            }

            if (!saveAsCentral)
            {
                if (NewSiteName.Length == 0 || !isValidSiteName(NewSiteName))
                    Status.Text = "Введите допустимое имя площадки.";
                else
                    DialogResult = true;
                return;
            }

            if (!int.TryParse(Backups.Text, out int backups) || backups <= 0)
            {
                Status.Text = "Укажите положительное целое число резервных копий.";
                return;
            }

            string commonFolder = Folder.Text.Trim().Trim('"');
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectBatchRow row in selected)
            {
                string folder = commonFolder.Length == 0 ? row.CurrentFolder : commonFolder;
                if (string.IsNullOrWhiteSpace(folder))
                {
                    Status.Text = row.Title + " — выберите общую папку.";
                    return;
                }

                try
                {
                    row.Target = BatchFileNaming.GetTarget(folder, row.FileName);
                    if (!targets.Add(ModelSources.ModelPathKey(row.Target)))
                    {
                        Status.Text = "У нескольких моделей одинаковый путь сохранения — " + row.Target;
                        return;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is FormatException ||
                    ex is IOException || ex is NotSupportedException)
                {
                    Status.Text = row.Title + " — " + ex.Message;
                    return;
                }
            }
            MaximumBackups = backups;
            DialogResult = true;
        }
    }

    internal sealed class ProjectChoice
    {
        internal ProjectChoice(string name, string id)
        {
            Name = name;
            Id = id;
        }

        public string Name { get; }
        internal string Id { get; }
    }

    internal sealed class ProjectBatchRow : INotifyPropertyChanged
    {
        private bool isSelected = true;

        internal ProjectBatchRow(string title, string details)
        {
            Title = title;
            Details = details;
        }

        public string Title { get; internal set; }
        public string Details { get; internal set; }
        public string Status { get; internal set; }
        public bool CanSelect { get; internal set; } = true;
        public string FileName { get; set; }
        public ProjectChoice[] Sites { get; set; }
        public ProjectChoice SelectedSite { get; set; }
        public ProjectChoice[] Previews { get; set; }
        public ProjectChoice SelectedPreview { get; set; }
        internal string CurrentFolder { get; set; }
        internal string Target { get; set; }

        public bool IsSelected
        {
            get => CanSelect && isSelected;
            set
            {
                bool selected = value && CanSelect;
                if (selected == isSelected)
                    return;
                isSelected = selected;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }
}
