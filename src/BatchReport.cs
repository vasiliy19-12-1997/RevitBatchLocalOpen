using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace RevitBatchLocalOpen
{
    internal static class BatchReport
    {
        internal static void Save(StringBuilder report, string path)
        {
            if (path == null)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, report.ToString(), new UTF8Encoding(true));
                report.AppendLine();
                report.AppendLine("Отчёт сохранён в " + path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                report.AppendLine("Не удалось записать отчёт — " + ex.Message);
            }
        }

        internal static void Show(IntPtr owner, string title, string report,
            Action<StackPanel> addActions = null, Action onClosed = null)
        {
            var window = new Window
            {
                Title = title,
                Width = 760,
                Height = 460,
                MinWidth = 480,
                MinHeight = 240,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };
            new WindowInteropHelper(window).Owner = owner;

            var panel = new DockPanel { Margin = new Thickness(16) };
            var close = new Button
            {
                Content = "Закрыть",
                Padding = new Thickness(18, 5, 18, 5),
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            close.Click += (sender, args) => window.Close();
            DockPanel.SetDock(close, Dock.Bottom);
            panel.Children.Add(close);
            if (addActions != null)
            {
                var actions = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
                addActions(actions);
                DockPanel.SetDock(actions, Dock.Bottom);
                panel.Children.Add(actions);
            }
            if (onClosed != null)
                window.Closed += (sender, args) => onClosed();
            panel.Children.Add(new TextBox
            {
                Text = report,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8)
            });
            window.Content = panel;
            window.Show();
        }
    }
}
