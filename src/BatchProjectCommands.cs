using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitBatchLocalOpen
{
    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchRenameSitesCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
            BatchProjects.Run(commandData.Application, saveAsCentral: false);
    }

    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchSaveCentralCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
            BatchProjects.Run(commandData.Application, saveAsCentral: true);
    }

    internal static class BatchProjects
    {
        internal static Result Run(UIApplication app, bool saveAsCentral)
        {
            string title = saveAsCentral ? "Пакетное сохранение как хранилища" : "Пакетное переименование площадок";
            var models = new List<(Document Document, ProjectBatchRow Row)>();
            var report = new StringBuilder();
            Document active = app.ActiveUIDocument?.Document;
            var documents = app.Application.Documents.Cast<Document>().ToList();
            if (active != null && !documents.Contains(active))
                documents.Add(active);
            foreach (Document document in documents.Where(item => !item.IsLinked && !item.IsFamilyDocument))
                models.Add((document, CreateRow(document, document.Equals(active), saveAsCentral, models.Count + 1)));

            if (models.Count == 0)
            {
                BatchReport.Show(app.MainWindowHandle, title, "В текущем сеансе нет открытых проектов.");
                return Result.Cancelled;
            }

            var window = new BatchProjectWindow(models.Select(model => model.Row).ToArray(), saveAsCentral, NamingUtils.IsValidName);
            new WindowInteropHelper(window).Owner = app.MainWindowHandle;
            if (window.ShowDialog() != true)
                return Result.Cancelled;

            int succeeded = 0;
            int selected = 0;
            foreach (var model in models.Where(item => item.Row.IsSelected))
            {
                selected++;
                try
                {
                    string status = saveAsCentral
                        ? SaveCentral(model.Document, model.Row, window)
                        : RenameSite(model.Document, model.Row.SelectedSite, window.NewSiteName);
                    report.AppendLine(model.Row.Title + " — " + status);
                    succeeded++;
                }
                catch (Exception ex)
                {
                    report.AppendLine(model.Row.Title + " — " + ex.Message);
                }
            }
            report.AppendLine();
            report.AppendLine($"Обработано моделей: {succeeded} из {selected}.");
            string reportPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitBatchLocalOpen", app.Application.VersionNumber, saveAsCentral ? "SaveAsCentral" : "ProjectSites",
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 12) + ".txt");
            BatchReport.Save(report, reportPath);
            BatchReport.Show(app.MainWindowHandle, title, report.ToString());
            return Result.Succeeded;
        }

        private static ProjectBatchRow CreateRow(Document document, bool active, bool save, int index)
        {
            var row = new ProjectBatchRow($"Модель #{index}", active ? "Активная модель" : null);
            try
            {
                ReadIdentity(document, active, row);
            }
            catch (Exception ex)
            {
                row.Status = "Часть сведений о модели недоступна — " + ex.Message;
            }

            if (save && (!document.IsDetached || !document.IsWorkshared || document.IsModelInCloud))
            {
                row.CanSelect = false;
                row.Status = "Для сохранения как хранилища нужно отсоединить модель с сохранением рабочих наборов.";
            }
            else if (save)
            {
                try
                {
                    row.Previews = GetPreviewViews(document);
                    row.SelectedPreview = row.Previews[0];
                }
                catch (Exception ex)
                {
                    row.Status = "Будет использована миниатюра из настроек модели. Список видов недоступен — " + ex.Message;
                }
            }
            else
            {
                ReadSites(document, row);
            }
            return row;
        }

        private static void ReadIdentity(Document document, bool active, ProjectBatchRow row)
        {
            string title = document.Title;
            if (!string.IsNullOrWhiteSpace(title))
            {
                row.Title = title;
                row.FileName = BatchFileNaming.Suggest(title);
            }
            string source = BatchModelSession.GetSource(document);
            if (!string.IsNullOrWhiteSpace(source))
            {
                row.Title = ModelSources.FileName(source);
                row.FileName = BatchFileNaming.Suggest(row.Title);
                row.Details = active ? "Активная модель · " + source : source;
                if (!ModelSources.IsServer(source) && Path.IsPathRooted(source))
                    row.CurrentFolder = Path.GetDirectoryName(source);
            }
            else
            {
                ProjectInfo info = document.ProjectInformation;
                row.Details = string.Join(" · ", new[] { row.Details, info?.Number, info?.Name, document.ActiveView?.Name }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
            }
        }

        private static void ReadSites(Document document, ProjectBatchRow row)
        {
            var sites = new List<ProjectChoice>();
            try
            {
                sites.AddRange(document.ProjectLocations.Cast<ProjectLocation>()
                    .Select(site => new ProjectChoice(site.Name, site.UniqueId)));
            }
            catch (Exception ex)
            {
                row.Status = "Список площадок недоступен — " + ex.Message;
            }

            try
            {
                ProjectLocation active = document.ActiveProjectLocation;
                if (active != null)
                {
                    row.SelectedSite = sites.FirstOrDefault(site => site.Id == active.UniqueId);
                    if (row.SelectedSite == null)
                    {
                        row.SelectedSite = new ProjectChoice(active.Name, active.UniqueId);
                        sites.Insert(0, row.SelectedSite);
                    }
                }
            }
            catch (Exception ex)
            {
                row.Status = "Revit проверит активную площадку при запуске — " + ex.Message;
            }

            if (row.SelectedSite == null)
            {
                row.SelectedSite = new ProjectChoice("Активная площадка", null);
                sites.Insert(0, row.SelectedSite);
            }
            row.Sites = sites.ToArray();
        }

        private static ProjectChoice[] GetPreviewViews(Document document)
        {
            var choices = new List<ProjectChoice> { new ProjectChoice("По настройкам модели", null) };
            using (DocumentPreviewSettings settings = document.GetDocumentPreviewSettings())
            using (var views = new FilteredElementCollector(document))
            {
                choices.AddRange(views.OfClass(typeof(View)).Cast<View>()
                    .Where(view => !view.IsTemplate && settings.IsViewIdValidForPreview(view.Id))
                    .Select(view => new ProjectChoice(view is ViewSheet sheet
                        ? $"Лист {sheet.SheetNumber} — {sheet.Name}"
                        : view.Name, view.UniqueId))
                    .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase));
            }
            return choices.ToArray();
        }

        private static string RenameSite(Document document, ProjectChoice choice, string newName)
        {
            EnsureWritable(document);
            ProjectLocation location = choice?.Id == null
                ? document.ActiveProjectLocation
                : document.GetElement(choice.Id) as ProjectLocation;
            if (location == null)
                throw new InvalidOperationException("Выбранная площадка недоступна.");

            string oldName = location.Name;
            if (string.Equals(oldName, newName, StringComparison.Ordinal))
                return $"Имя площадки уже «{newName}».";
            using (var transaction = new Transaction(document, "Переименовать площадку"))
            {
                if (transaction.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Revit не начал транзакцию.");
                location.Name = newName;
                if (transaction.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit не подтвердил переименование.");
            }
            return $"«{oldName}» → «{newName}».";
        }

        private static string SaveCentral(Document document, ProjectBatchRow row, BatchProjectWindow window)
        {
            EnsureWritable(document);
            if (!document.IsDetached || !document.IsWorkshared || document.IsModelInCloud)
                throw new InvalidOperationException("Для сохранения нужна отсоединённая модель с рабочими наборами.");

            string target = row.Target;
            string folder = Path.GetDirectoryName(target);
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException("Папка недоступна — " + folder);
            if (File.Exists(target) || Directory.Exists(target) ||
                Directory.Exists(Path.Combine(folder, Path.GetFileNameWithoutExtension(target) + "_backup")))
                throw new IOException("Файл или его папка резервных копий уже существует — " + target);

            using (var options = new SaveAsOptions
            {
                Compact = window.CompactFile,
                MaximumBackups = window.MaximumBackups,
                OverwriteExistingFile = false
            })
            using (var worksharing = new WorksharingSaveAsOptions
            {
                SaveAsCentral = true,
                OpenWorksetsDefault = new[]
                {
                    SimpleWorksetConfiguration.AskUserToSpecify,
                    SimpleWorksetConfiguration.AllWorksets,
                    SimpleWorksetConfiguration.AllEditable,
                    SimpleWorksetConfiguration.LastViewed
                }[window.DefaultWorksetsIndex]
            })
            using (DocumentPreviewSettings preview = document.GetDocumentPreviewSettings())
            {
                if (row.SelectedPreview?.Id != null)
                    options.PreviewViewId = document.GetElement(row.SelectedPreview.Id)?.Id ??
                        throw new InvalidOperationException("Выбранный вид для миниатюры недоступен.");
                options.SetWorksharingOptions(worksharing);
                if (window.UpdatePreview)
                    preview.ForceViewUpdate(true);
                document.SaveAs(target, options);
            }
            return "Сохранено как хранилище — " + target;
        }

        private static void EnsureWritable(Document document)
        {
            if (!document.IsValidObject || document.IsReadOnly || document.IsModifiable)
                throw new InvalidOperationException("Revit сейчас не может записать изменения в модель.");
        }
    }
}
