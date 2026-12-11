using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitBatchLocalOpen
{
    internal sealed class ProjectInfoReleaseTarget
    {
        internal ProjectInfoReleaseTarget(string central, string recordedCentral, string owner)
        {
            Central = central;
            RecordedCentral = recordedCentral;
            Owner = owner.Trim();
        }

        internal string Central { get; }
        internal string RecordedCentral { get; }
        internal string Owner { get; }

        internal bool IsOwnedBy(string username) =>
            !string.IsNullOrWhiteSpace(username) &&
            string.Equals(Owner, username.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class ProjectInfoRelease : IExternalEventHandler
    {
        private readonly List<ProjectInfoReleaseTarget> pending;
        private ExternalEvent request;
        private TextBlock status;
        private Button run;
        private bool closed;

        private ProjectInfoRelease(IEnumerable<ProjectInfoReleaseTarget> targets)
        {
            pending = targets.GroupBy(target => ModelSources.ModelPathKey(target.RecordedCentral ?? target.Central),
                StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
        }

        internal static void Show(IntPtr owner, string title, string report, IEnumerable<ProjectInfoReleaseTarget> targets)
        {
            var release = new ProjectInfoRelease(targets);
            release.request = ExternalEvent.Create(release);
            try
            {
                BatchReport.Show(owner, title, report, release.AddControls, release.DisposeRequest);
            }
            catch
            {
                release.DisposeRequest();
                throw;
            }
        }

        private void AddControls(StackPanel panel)
        {
            status = new TextBlock
            {
                Text = "Для моделей с занятыми «Сведениями о проекте» будут освобождены все рабочие наборы и " +
                    "заимствованные элементы текущего пользователя.",
                TextWrapping = TextWrapping.Wrap
            };
            run = new Button
            {
                Content = "Синхронизировать, освободить и закрыть",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(12, 4, 12, 4)
            };
            run.Click += (sender, args) =>
            {
                if (request.Raise() == ExternalEventRequest.Accepted)
                {
                    run.IsEnabled = false;
                    status.Text = "Ожидание Revit…";
                }
                else
                {
                    status.Text = "Revit занят. Повторите запуск.";
                }
            };
            panel.Children.Add(status);
            panel.Children.Add(run);
        }

        private void DisposeRequest()
        {
            if (closed)
                return;
            closed = true;
            request.Dispose();
        }

        public string GetName() => "Пакетное освобождение сведений о проекте";

        public void Execute(UIApplication app)
        {
            if (closed)
                return;

            try
            {
                string username = app.Application.Username;
                ProjectInfoReleaseTarget[] selected = pending.Where(target => target.IsOwnedBy(username)).ToArray();
                if (selected.Length == 0)
                {
                    status.Text = $"Текущий пользователь: {username}. {GetPendingOwners()}";
                    return;
                }

                string version = app.Application.VersionNumber;
                string temporaryRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RevitBatchLocalOpen", version, "OwnershipTemp");
                var report = new StringBuilder();
                report.AppendLine("Пользователь Revit — " + username);
                foreach (ProjectInfoReleaseTarget target in selected)
                {
                    report.AppendLine();
                    report.AppendLine(target.Central);
                    if (ReleaseModel(app, username, temporaryRoot, target, report))
                        pending.Remove(target);
                }

                status.Text = GetPendingOwners();
                BatchReport.Save(report, BatchOwnershipCommand.GetReportPath(version));
                BatchReport.Show(app.MainWindowHandle, "Освобождение сведений о проекте — отчёт", report.ToString());
            }
            catch (Exception ex)
            {
                status.Text = "Команда прервана — " + ex.Message;
            }
            finally
            {
                run.IsEnabled = pending.Count > 0;
            }
        }

        private string GetPendingOwners()
        {
            if (pending.Count == 0)
                return "Пакет обработан.";

            string owners = string.Join(", ", pending.Select(target => target.Owner)
                .Distinct(StringComparer.OrdinalIgnoreCase));
            return $"Моделей осталось: {pending.Count}. Владельцы — {owners}. " +
                "При необходимости измените имя в «Файл → Параметры → Общие» и нажмите кнопку снова.";
        }

        private static bool ReleaseModel(UIApplication app, string username, string temporaryRoot,
            ProjectInfoReleaseTarget target, StringBuilder report)
        {
            string folder = Path.Combine(temporaryRoot, Guid.NewGuid().ToString("N"));
            string localPath = Path.Combine(folder, "Local.rvt");
            string central = target.Central;
            Document document = null;
            bool processed = false;
            try
            {
                if (BatchOpenCommand.FindOpenWorksharingDocument(app, target.Central, target.RecordedCentral) != null)
                    throw new InvalidOperationException("Модель уже открыта. Закройте её и повторите запуск.");

                var existing = new HashSet<Document>(app.Application.Documents.Cast<Document>());
                using (ModelPath centralPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(central))
                using (ModelPath local = ModelPathUtils.ConvertUserVisiblePathToModelPath(localPath))
                {
                    Directory.CreateDirectory(folder);
                    WorksharingUtils.CreateNewLocal(centralPath, local);
                    Document opened = BatchOpenCommand.OpenWithOptions(app, local, false, WorksetMode.CloseAll, activate: false);
                    if (existing.Contains(opened))
                        throw new InvalidOperationException("Revit вернул уже открытый документ.");
                    document = opened;
                }

                central = BatchSynchronization.GetCentralForLocal(document, username, localPath);
                if (!ModelSources.SameModelPath(document.PathName, localPath) ||
                    !BatchOpenCommand.MatchesCentral(central, target.Central, target.RecordedCentral))
                    throw new InvalidOperationException("Revit не подтвердил новую локальную копию указанной модели.");
                if (document.IsModified)
                    throw new InvalidOperationException("В новой копии появились несохранённые изменения.");

                CheckoutStatus checkout = BatchOwnershipCommand.GetProjectInfoOwnership(document, out string owner);
                if (checkout != CheckoutStatus.OwnedByCurrentUser || !target.IsOwnedBy(owner))
                {
                    report.AppendLine(checkout == CheckoutStatus.NotOwned
                        ? "Сведения о проекте уже свободны."
                        : "Владелец изменился или не определён. Обновите отчёт о владельцах.");
                }
                else
                {
                    BatchSynchronization.Synchronize(document, compact: false);
                    CheckoutStatus remaining = BatchOwnershipCommand.GetProjectInfoOwnership(document, out owner);
                    if (remaining == CheckoutStatus.OwnedByCurrentUser || target.IsOwnedBy(owner))
                        throw new InvalidOperationException("После синхронизации освобождение сведений о проекте не подтверждено.");
                    if (!BatchSynchronization.ReportWorksets(document, report))
                        throw new InvalidOperationException("После синхронизации освобождение рабочих наборов не подтверждено.");
                    report.AppendLine("Сведения о проекте освобождены.");
                }
                processed = true;
            }
            catch (Exception ex)
            {
                report.AppendLine(ex.Message);
            }
            finally
            {
                bool closedCopy = false;
                if (document != null)
                {
                    try
                    {
                        if (!document.IsValidObject || document.IsModified || document.IsModifiable ||
                            !ModelSources.SameModelPath(document.PathName, localPath) || !document.Close(false))
                            throw new InvalidOperationException("Revit не подтвердил закрытие временной копии.");
                        closedCopy = true;
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine(ex.Message);
                    }
                }

                if (processed && closedCopy)
                {
                    try
                    {
                        LocalCopyCleanup.RecycleTemporaryCopy(localPath, central, temporaryRoot);
                        report.AppendLine("Модель закрыта. Временная копия перемещена в корзину.");
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine("Не удалось удалить временную копию — " + ex.Message);
                    }
                }

                if (Directory.Exists(folder))
                    report.AppendLine("Временная папка — " + folder);
            }
            return processed;
        }
    }
}
