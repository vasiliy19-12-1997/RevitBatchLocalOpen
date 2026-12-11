using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RevitBatchLocalOpen
{
    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchOpenCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            var setup = new BatchWindow(app.Application.VersionNumber, app.Application.Username,
                app.Application.GetRevitServerNetworkHosts, PickRevitModel);
            new WindowInteropHelper(setup).Owner = app.MainWindowHandle;
            if (setup.ShowDialog() != true)
                return Result.Cancelled;

            var report = new StringBuilder();
            string reportPath = null;
            string runFolder = null;
            try
            {
                string folder = Path.Combine(ModelSources.GetLocalRoot(setup.LocalRoot),
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                    Guid.NewGuid().ToString("N").Substring(0, 12));
                Directory.CreateDirectory(folder);
                reportPath = Path.Combine(folder, "Отчёт.txt");
                runFolder = folder;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is FormatException || ex is NotSupportedException)
            {
                report.AppendLine("Папка локальных копий недоступна — " + ex.Message);
            }

            try
            {
                Run(app, setup.Sources, setup.Worksets, setup.OpenTransmittedCopies, setup.OpenWithAudit, runFolder, report);
            }
            catch (Exception ex)
            {
                report.AppendLine("Пакетное открытие прервано — " + ex.Message);
            }

            BatchReport.Save(report, reportPath);
            BatchReport.Show(app.MainWindowHandle, "Пакетное открытие моделей — отчёт", report.ToString());
            // The report owns per-model errors. Returning Failed would display another Revit dialog.
            return Result.Succeeded;
        }

        internal static string PickRevitModel()
        {
            using (var picker = new Autodesk.Revit.UI.FileOpenDialog("Модели Revit (*.rvt)|*.rvt")
            {
                Title = "Добавить модель Revit в пакет"
            })
            {
                if (picker.Show() != ItemSelectionDialogResult.Confirmed)
                    return null;
                using (ModelPath path = picker.GetSelectedModelPath())
                    return path == null ? null : ModelSources.NormalizeModelPath(
                        ModelPathUtils.ConvertModelPathToUserVisiblePath(path));
            }
        }

        private static void Run(
            UIApplication app, SourceList sources, WorksetMode worksets, bool openTransmittedCopies, bool audit,
            string runFolder, StringBuilder report)
        {
            report.AppendLine("Revit " + app.Application.VersionNumber + " | " + DateTime.Now.ToString("g"));
            report.AppendLine(audit ? "Режим открытия — с проверкой (Audit)." : "Режим открытия — обычный.");
            if (runFolder != null)
                report.AppendLine("Папка локальных копий — " + runFolder);
            foreach (string issue in sources.Issues)
                report.AppendLine("Ошибка источника — " + issue);

            var timer = Stopwatch.StartNew();
            int opened = 0;
            for (int i = 0; i < sources.Models.Count; i++)
            {
                string source = sources.Models[i];
                report.AppendLine();
                report.AppendLine($"[{i + 1}/{sources.Models.Count}] {source}");
                if (OpenModel(app, source, i + 1, worksets, openTransmittedCopies, audit, runFolder, report))
                    opened++;
            }

            report.AppendLine();
            report.AppendLine($"Открыто моделей: {opened} из {sources.Models.Count}. " +
                $"Ошибок при чтении источников: {sources.Issues.Count}. Время: {timer.Elapsed:g}.");
        }

        private static bool OpenModel(
            UIApplication app, string source, int index, WorksetMode worksets, bool openTransmittedCopies, bool audit,
            string runFolder, StringBuilder report)
        {
            string localFile = null;
            string stage = "Проверка исходной модели";
            EventHandler<DialogBoxShowingEventArgs> handler = (sender, args) => HandleDialog(args, report);
            app.DialogBoxShowing += handler;
            try
            {
                report.AppendLine("Источник — " + StorageLabel(source));
                string centralSource = ResolveCentralSource(source, report, out string recordedCentral, out bool transmitted);
                if (transmitted)
                {
                    report.AppendLine("Переданный RVT. Revit запрещает создавать из него рабочую локальную копию для синхронизации.");
                    if (!openTransmittedCopies)
                    {
                        report.AppendLine("Чтобы открыть файл, включите «Открывать переданные RVT отдельными копиями без синхронизации».");
                        return false;
                    }

                    stage = "Копирование переданного RVT";
                    localFile = GetCopyPath(runFolder, index, source);
                    File.Copy(source, localFile, overwrite: false);

                    stage = "Открытие переданного RVT с отсоединением";
                    using (ModelPath targetPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(localFile))
                    {
                        Document detached = OpenWithOptions(app, targetPath, audit, worksets,
                            DetachFromCentralOption.DetachAndPreserveWorksets);
                        if (!detached.IsDetached)
                            throw new InvalidOperationException("Revit открыл файл, но не подтвердил отсоединение.");
                        BatchModelSession.Remember(detached, source);
                        report.AppendLine("Открыта отсоединённая копия — " + localFile);
                        report.AppendLine("Синхронизация с исходным центром для этой копии недоступна.");
                        ReportWorksets(detached, worksets, report);
                        return true;
                    }
                }

                if (centralSource == null)
                {
                    stage = "Открытие RVT без совместной работы";
                    Document opened = OpenStandalone(app, source, audit);
                    report.AppendLine("Открыт исходный RVT без совместной работы.");
                    if (opened.IsReadOnly)
                        report.AppendLine("Revit открыл модель только для чтения.");
                    return true;
                }

                report.AppendLine($"Центральная модель ({StorageLabel(centralSource)}) — {centralSource}");
                using (ModelPath centralPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(centralSource))
                {
                    EnsureCentralNotOpen(app, centralSource, recordedCentral);

                    stage = "Создание новой локальной копии";
                    localFile = GetCopyPath(runFolder, index, centralSource);
                    using (ModelPath targetPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(localFile))
                    {
                        WorksharingUtils.CreateNewLocal(centralPath, targetPath);

                        // Verify the central connection on the opened document rather than its pre-open file header.
                        stage = "Открытие локальной копии";
                        Document opened = OpenWithOptions(app, targetPath, audit, worksets);
                        report.AppendLine("Открыт файл — " + opened.PathName);
                        RecordCreatedCopy(opened, localFile, centralSource, recordedCentral, app.Application.Username, report);
                        ReportWorksharing(opened, localFile, centralSource, recordedCentral, report);
                        ReportWorksets(opened, worksets, report);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                report.AppendLine($"{stage} — {ex.GetType().Name}: {ex.Message}");
                if (localFile != null && File.Exists(localFile))
                    report.AppendLine("Файл на диске — " + localFile);
                return false;
            }
            finally
            {
                app.DialogBoxShowing -= handler;
            }
        }

        private static string GetCopyPath(string runFolder, int index, string source)
        {
            if (runFolder == null)
                throw new InvalidOperationException("Укажите доступную папку на локальном диске для копий.");
            return Path.Combine(runFolder, index.ToString("D3", CultureInfo.InvariantCulture) + "_" + ModelSources.FileName(source));
        }

        private static Document OpenStandalone(UIApplication app, string source, bool audit)
        {
            if (!audit)
                return app.OpenAndActivateDocument(source)?.Document ??
                    throw new InvalidOperationException("Revit не вернул открытый документ.");

            if (app.Application.Documents.Cast<Document>().Any(document =>
                !document.IsLinked && !document.IsModelInCloud && ModelSources.SameModelPath(document.PathName, source)))
                throw new InvalidOperationException("Модель уже открыта. Закройте её перед открытием с проверкой.");

            using (ModelPath path = ModelPathUtils.ConvertUserVisiblePathToModelPath(source))
                return OpenWithOptions(app, path, audit: true);
        }

        internal static Document OpenWithOptions(UIApplication app, ModelPath path, bool audit,
            WorksetMode? worksets = null, DetachFromCentralOption detach = DetachFromCentralOption.DoNotDetach,
            bool activate = true)
        {
            using (var options = new OpenOptions { Audit = audit, DetachFromCentralOption = detach })
            using (WorksetConfiguration configuration = worksets.HasValue
                ? new WorksetConfiguration(GetWorksetConfiguration(worksets.Value))
                : null)
            {
                if (configuration != null)
                    options.SetOpenWorksetsConfiguration(configuration);
                Document document = activate
                    ? app.OpenAndActivateDocument(path, options, false)?.Document
                    : app.Application.OpenDocumentFile(path, options);
                return document ??
                    throw new InvalidOperationException("Revit не вернул открытый документ.");
            }
        }

        internal static string ResolveCentralSource(
            string source, StringBuilder report, out string recordedCentral, out bool transmitted)
        {
            recordedCentral = null;
            transmitted = false;
            if (ModelSources.IsServer(source))
                return source;

            using (BasicFileInfo info = BasicFileInfo.Extract(source))
            {
                if (info.IsSavedInLaterVersion)
                    throw new InvalidOperationException($"RVT сохранён в более новой версии Revit ({info.Format}).");

                if (info.IsWorkshared)
                {
                    using (ModelPath path = ModelPathUtils.ConvertUserVisiblePathToModelPath(source))
                    using (TransmissionData transmission = TransmissionData.ReadTransmissionData(path))
                        transmitted = transmission?.IsTransmitted == true;
                    if (transmitted)
                        return null;
                }

                switch (GetFileKind(info))
                {
                    case FileModelKind.Standalone:
                        return null;
                    case FileModelKind.Central:
                        recordedCentral = ReadCentralFileMetadata(info);
                        return source;
                    case FileModelKind.WorksharingLocal:
                        string central = ModelSources.NormalizeModelPath(info.CentralPath);
                        report?.AppendLine("Запрошена новая рабочая копия из центра, указанного в исходной локальной модели.");
                        if (report != null && !info.AllLocalChangesSavedToCentral)
                            report.AppendLine("Несинхронизированные изменения остаются в исходной локальной модели.");
                        if (!ModelSources.IsServer(central))
                        {
                            using (BasicFileInfo centralInfo = BasicFileInfo.Extract(central))
                                recordedCentral = ReadCentralFileMetadata(centralInfo);
                        }
                        return central;
                    default:
                        throw new InvalidOperationException("Revit не определил RVT как центральную модель или её рабочую копию.");
                }
            }
        }

        private static FileModelKind GetFileKind(BasicFileInfo info) =>
            ModelSources.ClassifyFile(info.IsWorkshared, info.IsCentral, info.IsLocal, info.IsCreatedLocal);

        private static string ReadCentralFileMetadata(BasicFileInfo info)
        {
            if (GetFileKind(info) != FileModelKind.Central)
                throw new InvalidOperationException("По указанному адресу отсутствует центральная модель.");
            if (!info.IsSavedInCurrentVersion)
                throw new InvalidOperationException($"Центральный RVT сохранён в Revit {info.Format}. " +
                    "Для создания новой локальной копии запустите ту же основную версию Revit.");
            return string.IsNullOrWhiteSpace(info.CentralPath) ? null : ModelSources.NormalizeModelPath(info.CentralPath);
        }

        private static void EnsureCentralNotOpen(UIApplication app, string source, string recorded)
        {
            if (FindOpenWorksharingDocument(app, source, recorded) != null)
                throw new InvalidOperationException("Эта центральная модель или её локальная копия уже открыта.");
        }

        internal static Document FindOpenWorksharingDocument(UIApplication app, string source, string recorded)
        {
            foreach (Document document in app.Application.Documents)
            {
                if (document.IsLinked || !document.IsWorkshared || document.IsDetached || document.IsModelInCloud)
                    continue;
                using (ModelPath existingCentral = document.GetWorksharingCentralModelPath())
                {
                    if (existingCentral != null &&
                        MatchesCentral(ModelPathUtils.ConvertModelPathToUserVisiblePath(existingCentral), source, recorded))
                        return document;
                }
            }
            return null;
        }

        internal static bool MatchesCentral(string actual, string source, string recorded) =>
            ModelSources.SameModelPath(actual, source) || ModelSources.SameModelPath(actual, recorded);

        private static string StorageLabel(string path)
        {
            switch (ModelSources.GetStorage(path))
            {
                case ModelStorage.RevitServer: return "Revit Server";
                case ModelStorage.NetworkFile: return "сетевой файл";
                default: return "локальный файл";
            }
        }

        private static WorksetConfigurationOption GetWorksetConfiguration(WorksetMode mode)
        {
            switch (mode)
            {
                case WorksetMode.CloseAll: return WorksetConfigurationOption.CloseAllWorksets;
                case WorksetMode.OpenAll: return WorksetConfigurationOption.OpenAllWorksets;
                case WorksetMode.LastViewed: return WorksetConfigurationOption.OpenLastViewed;
                default: throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        private static void RecordCreatedCopy(
            Document document, string target, string source, string recorded, string username, StringBuilder report)
        {
            try
            {
                // The caller has successfully run CreateNewLocal for target.
                VerifiedLocalCopies.Record(document.GetHashCode(), target, source, recorded, username);
                report.AppendLine("Сведения о созданной рабочей копии сохранены рядом с RVT.");
            }
            catch (Exception ex)
            {
                report.AppendLine("Не удалось записать сведения о созданной рабочей копии — " + ex.Message);
            }
        }

        private static void ReportWorksharing(
            Document document, string target, string source, string recorded, StringBuilder report)
        {
            try
            {
                if (!document.IsWorkshared || document.IsDetached)
                {
                    report.AppendLine("Внимание: открытый документ не подключён к центральной модели.");
                    return;
                }

                if (!ModelSources.SameModelPath(document.PathName, target))
                {
                    report.AppendLine("Внимание: путь открытого файла отличается от пути новой локальной копии.");
                    return;
                }

                using (ModelPath currentCentral = document.GetWorksharingCentralModelPath())
                {
                    string actualCentral = currentCentral == null ? null :
                        ModelPathUtils.ConvertModelPathToUserVisiblePath(currentCentral);
                    if (!MatchesCentral(actualCentral, source, recorded) || ModelSources.SameModelPath(actualCentral, target))
                    {
                        report.AppendLine("Внимание: центр открытого документа — " + (actualCentral ?? "не определён") +
                            ". Ожидался — " + source + (recorded == null ? "." : " или " + recorded + "."));
                        return;
                    }

                    report.AppendLine("Связь с центральной моделью подтверждена — " + actualCentral);
                    if (document.IsReadOnly || document.IsReadOnlyFile)
                        report.AppendLine("Внимание: Revit открыл рабочую копию только для чтения.");
                }
            }
            catch (Exception ex)
            {
                report.AppendLine("Не удалось проверить связь с центральной моделью — " + ex.Message);
            }
        }

        private static void ReportWorksets(Document document, WorksetMode mode, StringBuilder report)
        {
            try
            {
                using (var worksets = new FilteredWorksetCollector(document))
                {
                    Workset[] userWorksets = worksets.OfKind(WorksetKind.UserWorkset).ToArray();
                    string[] open = userWorksets.Where(workset => workset.IsOpen).Select(workset => workset.Name).ToArray();
                    report.AppendLine($"Пользовательские рабочие наборы открыты: {open.Length} из {userWorksets.Length}.");
                    if (mode == WorksetMode.CloseAll && open.Length > 0)
                        report.AppendLine("Revit оставил открытыми — " + string.Join(", ", open));
                    if (mode == WorksetMode.OpenAll && open.Length != userWorksets.Length)
                        report.AppendLine("Revit оставил закрытыми — " +
                            string.Join(", ", userWorksets.Where(workset => !workset.IsOpen).Select(workset => workset.Name)));
                }
            }
            catch (Exception ex)
            {
                report.AppendLine("Не удалось проверить состояние рабочих наборов — " + ex.Message);
            }
        }

        internal static void HandleDialog(DialogBoxShowingEventArgs args, StringBuilder report)
        {
            string id = args.DialogId;
            string details = null;
            int result = 0;
            try
            {
                if (args is MessageBoxShowingEventArgs message)
                {
                    details = message.Message;
                    int candidate = DialogPolicy.MessageBoxResult(message.DialogType);
                    if (candidate != 0 && args.OverrideResult(candidate))
                        result = candidate;
                }
                else if (args is TaskDialogShowingEventArgs task)
                {
                    details = task.Message;
                    if (id == DialogPolicy.UnresolvedReferences &&
                        args.OverrideResult(DialogPolicy.IgnoreUnresolvedReferences))
                    {
                        result = DialogPolicy.IgnoreUnresolvedReferences;
                    }
                    else
                    {
                        foreach (int candidate in new[] { DialogPolicy.Cancel, DialogPolicy.No, DialogPolicy.Close, DialogPolicy.Ok })
                        {
                            if (args.OverrideResult(candidate))
                            {
                                result = candidate;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                report?.AppendLine("Ошибка обработки сообщения Revit — " + ex.Message);
            }

            string status = result == 0 ? "передано пользователю" : $"закрыто автоматически ({result})";
            report?.AppendLine($"Сообщение Revit {id} — {status}");
            if (!string.IsNullOrWhiteSpace(details))
                report?.AppendLine(details.Trim());
        }
    }

    public sealed class BatchOpenAvailability : IExternalCommandAvailability
    {
        public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories) => true;
    }
}
