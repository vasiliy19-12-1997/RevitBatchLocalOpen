using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitBatchLocalOpen
{
    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchSyncCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
            BatchSynchronization.Run(commandData.Application, false);
    }

    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchCompactSyncCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
            BatchSynchronization.Run(commandData.Application, true);
    }

    internal static class BatchSynchronization
    {
        private static readonly PropertyInfo OpenedLocalModel = GetWorksharingFlag("IsLocalModel");
        private static readonly PropertyInfo OpenedCentralModel = GetWorksharingFlag("IsCentralModel");

        internal static Result Run(UIApplication app, bool compact)
        {
            string username = app.Application.Username;
            var documents = new Dictionary<SyncModel, Document>();
            foreach (Document document in app.Application.Documents)
            {
                if (document.IsLinked || document.IsFamilyDocument)
                    continue;

                string central = null;
                string error = null;
                try
                {
                    central = GetCentralForLocal(document, username);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                string title = string.IsNullOrWhiteSpace(document.Title) ? "Модель Revit" : document.Title;
                documents.Add(new SyncModel(title, document.PathName, central, error), document);
            }

            var selection = new BatchSyncWindow(documents.Keys
                .OrderByDescending(item => item.CanSynchronize).ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray(), compact);
            new WindowInteropHelper(selection).Owner = app.MainWindowHandle;
            if (selection.ShowDialog() != true)
                return Result.Cancelled;

            var timer = Stopwatch.StartNew();
            var report = new StringBuilder();
            report.AppendLine($"Revit {app.Application.VersionNumber} | {DateTime.Now:g} | {username}");
            report.AppendLine(compact ? "Синхронизация со сжатием центров" : "Синхронизация без сжатия центров");
            bool closeAfterSync = selection.CloseAfterSync;
            bool deleteLocalCopies = selection.DeleteLocalCopies;
            if (closeAfterSync)
                report.AppendLine("После успешной синхронизации модели закрываются.");
            report.AppendLine(deleteLocalCopies
                ? "Копии с подтверждённым освобождением рабочих наборов закрываются и перемещаются в корзину."
                : "Локальные копии сохраняются.");
            SyncModel[] selectedModels = selection.SelectedModels;
            var cleanup = new List<(SyncModel Model, Document Document, bool Recycle)>();
            int synchronized = 0;
            int unconfirmed = 0;
            for (int i = 0; i < selectedModels.Length; i++)
            {
                SyncModel model = selectedModels[i];
                Document document = documents[model];
                report.AppendLine();
                report.AppendLine($"[{i + 1}/{selectedModels.Length}] {model.Title}");
                report.AppendLine("Локальная копия — " + model.LocalPath);
                report.AppendLine("Центральная модель — " + model.CentralPath);
                try
                {
                    string central = GetCentralForLocal(document, username);
                    if (!ModelSources.SameModelPath(central, model.CentralPath) ||
                        !ModelSources.SameModelPath(document.PathName, model.LocalPath))
                        throw new InvalidOperationException("Путь к локальной или центральной модели изменился. Выберите модель заново.");

                    Synchronize(document, compact);
                    synchronized++;
                    report.AppendLine("Синхронизация завершена.");
                    bool worksetsReleased = ReportWorksets(document, report);
                    if (!worksetsReleased)
                    {
                        unconfirmed++;
                        if (deleteLocalCopies)
                            report.AppendLine("Копия сохранена: освобождение всех рабочих наборов не подтверждено.");
                    }

                    bool recycle = deleteLocalCopies && worksetsReleased;
                    if (closeAfterSync || recycle)
                        cleanup.Add((model, document, recycle));
                }
                catch (Exception ex)
                {
                    report.AppendLine($"Синхронизация не завершилась штатно — {ex.GetType().Name}: {ex.Message}");
                    report.AppendLine("Освобождение рабочих наборов и элементов не подтверждено.");
                }
            }

            report.AppendLine();
            report.AppendLine($"Синхронизировано моделей: {synchronized} из {selectedModels.Length}.");
            report.AppendLine($"Синхронизировано без подтверждения освобождения всех рабочих наборов: {unconfirmed}.");
            if (cleanup.Count > 0)
                LocalCopyCleanup.CloseCopies(app, cleanup, report);
            report.AppendLine($"Время: {timer.Elapsed:g}.");

            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitBatchLocalOpen", app.Application.VersionNumber, "Synchronization",
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 12) + ".txt");
            BatchReport.Save(report, path);
            BatchReport.Show(app.MainWindowHandle, "Пакетная синхронизация — отчёт", report.ToString());
            return Result.Succeeded;
        }

        internal static string GetCentralForLocal(Document document, string username, string newlyCreatedPath = null)
        {
            if (!document.IsValidObject)
                throw new InvalidOperationException("Модель уже закрыта.");
            if (!document.IsWorkshared)
                throw new InvalidOperationException("Совместная работа отключена.");
            if (document.IsDetached)
                throw new InvalidOperationException("Модель отсоединена от центральной.");
            if (document.IsModelInCloud)
                throw new InvalidOperationException("Команда рассчитана на рабочие локальные копии файловых моделей и Revit Server.");
            if (document.IsReadOnly || document.IsReadOnlyFile)
                throw new InvalidOperationException("Модель открыта только для чтения.");
            if (document.IsModifiable)
                throw new InvalidOperationException("В модели ещё открыта транзакция Revit.");
            if (string.IsNullOrWhiteSpace(document.PathName) || ModelSources.IsServer(document.PathName))
                throw new InvalidOperationException("Откройте рабочую локальную копию центральной модели.");

            string centralPath;
            using (ModelPath central = document.GetWorksharingCentralModelPath())
            {
                if (central == null)
                    throw new InvalidOperationException("Revit не определил адрес центральной модели.");
                centralPath = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
            }

            bool? isCentralInSession = ReadWorksharingFlag(OpenedCentralModel, document);
            if (isCentralInSession == true || ModelSources.SameModelPath(document.PathName, centralPath))
                throw new InvalidOperationException("Открыта центральная модель. Для пакета нужна её рабочая локальная копия.");

            if (ModelSources.SameModelPath(document.PathName, newlyCreatedPath))
                return centralPath;

            // Revit can recognize an open local before its file header identifies it.
            if (isCentralInSession == false && ReadWorksharingFlag(OpenedLocalModel, document) == true)
                return centralPath;

            // CreateNewLocal records its output independently of the RVT header and command instance.
            if (VerifiedLocalCopies.Contains(document.GetHashCode(), document.PathName, centralPath, username) ||
                VerifiedLocalCopies.HasPreviousOpenReport(document.PathName, centralPath))
                return centralPath;

            using (BasicFileInfo file = BasicFileInfo.Extract(document.PathName))
            {
                if (ModelSources.ClassifyFile(file.IsWorkshared, file.IsCentral, file.IsLocal, file.IsCreatedLocal) !=
                    FileModelKind.WorksharingLocal)
                    throw new InvalidOperationException(
                        "Revit и сведения об открытии не подтвердили рабочую локальную копию. " +
                        "Локальный путь — " + document.PathName + ". Центр по данным Revit — " + centralPath + ".");
                if (!file.IsCreatedLocal && !string.IsNullOrWhiteSpace(file.Username) &&
                    !string.Equals(file.Username, username, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Локальная копия принадлежит пользователю {file.Username}.");
            }

            return centralPath;
        }

        private static PropertyInfo GetWorksharingFlag(string name)
        {
            PropertyInfo property = typeof(Document).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return property?.PropertyType == typeof(bool) ? property : null;
        }

        private static bool? ReadWorksharingFlag(PropertyInfo property, Document document)
        {
            try
            {
                return property == null ? (bool?)null : (bool)property.GetValue(document);
            }
            catch (Exception ex) when (ex is TargetInvocationException || ex is MemberAccessException)
            {
                return null;
            }
        }

        internal static void Synchronize(Document document, bool compact)
        {
            using (var transact = new TransactWithCentralOptions())
            using (var options = new SynchronizeWithCentralOptions
            {
                Compact = compact,
                SaveLocalBefore = true,
                SaveLocalAfter = true
            })
            using (var relinquish = new RelinquishOptions(true))
            {
                transact.SetLockCallback(new SkipLockedCentral());
                // Includes user, family, view and standards worksets, plus borrowed elements.
                options.SetRelinquishOptions(relinquish);
                document.SynchronizeWithCentral(transact, options);
            }
        }

        internal static bool ReportWorksets(Document document, StringBuilder report)
        {
            try
            {
                using (var collector = new FilteredWorksetCollector(document))
                {
                    string[] owned = collector.ToWorksets()
                        .Where(workset => workset.Kind != WorksetKind.OtherWorkset && workset.IsEditable)
                        .Select(workset => workset.Name).ToArray();
                    if (owned.Length == 0)
                    {
                        report.AppendLine("По данным Revit за текущим пользователем не осталось рабочих наборов. " +
                            "Освобождение заимствованных элементов включено в синхронизацию.");
                        return true;
                    }

                    report.AppendLine("За текущим пользователем по-прежнему числятся наборы — " + string.Join(", ", owned));
                }
            }
            catch (Exception ex)
            {
                report.AppendLine("Не удалось проверить, какие рабочие наборы остались у пользователя — " + ex.Message);
            }

            return false;
        }

        private sealed class SkipLockedCentral : ICentralLockedCallback
        {
            public bool ShouldWaitForLockAvailability() => false;
        }
    }
}
