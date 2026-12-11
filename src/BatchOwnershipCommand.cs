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
using Autodesk.Revit.UI.Events;

namespace RevitBatchLocalOpen
{
    [Transaction(TransactionMode.Manual)]
    [Journaling(JournalingMode.NoCommandData)]
    public sealed class BatchOwnershipCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication app = commandData.Application;
            string version = app.Application.VersionNumber;
            var setup = new BatchWindow(version, app.Application.Username,
                app.Application.GetRevitServerNetworkHosts, BatchOpenCommand.PickRevitModel, inspectOwners: true);
            new WindowInteropHelper(setup).Owner = app.MainWindowHandle;
            if (setup.ShowDialog() != true)
                return Result.Cancelled;

            var report = new StringBuilder();
            var targets = new List<ProjectInfoReleaseTarget>();
            int incomplete = setup.Sources.Issues.Count;
            var duplicateNames = new HashSet<string>(setup.Sources.Models
                .GroupBy(ModelSources.FileName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key), StringComparer.OrdinalIgnoreCase);

            foreach (string source in setup.Sources.Models)
            {
                var owners = new OwnershipReport();
                try
                {
                    if (!InspectModel(app, source, setup.CheckProjectInfoOwners, owners, out ProjectInfoReleaseTarget target))
                        incomplete++;
                    if (target != null)
                        targets.Add(target);
                }
                catch (Exception)
                {
                    incomplete++;
                }

                string modelName = ModelSources.FileName(source);
                owners.AppendModel(report, duplicateNames.Contains(modelName) ? source : modelName);
            }

            if (report.Length == 0)
                report.AppendLine("Записей с указанным владельцем не найдено.");
            if (incomplete > 0)
                report.AppendLine($"Не удалось полностью проверить источники: {incomplete}.");

            BatchReport.Save(report, GetReportPath(version));
            const string title = "Владельцы рабочих наборов и сведений о проекте";
            if (targets.Count > 0)
                ProjectInfoRelease.Show(app.MainWindowHandle, title, report.ToString(), targets);
            else
                BatchReport.Show(app.MainWindowHandle, title, report.ToString());
            return Result.Succeeded;
        }

        internal static string GetReportPath(string version)
        {
            string fileName = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 12) + ".txt";
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RevitBatchLocalOpen", version, "Ownership", fileName);
        }

        private static bool InspectModel(UIApplication app, string source, bool checkProjectInfo,
            OwnershipReport owners, out ProjectInfoReleaseTarget target)
        {
            target = null;
            string central = BatchOpenCommand.ResolveCentralSource(source, null, out string recorded, out bool transmitted);
            if (transmitted)
                return false;
            if (central == null)
                return true;

            bool complete = true;
            using (ModelPath path = ModelPathUtils.ConvertUserVisiblePathToModelPath(central))
            {
                try
                {
                    ReportWorksetOwners(path, owners);
                }
                catch (Exception)
                {
                    complete = false;
                }

                if (checkProjectInfo)
                {
                    if (!InspectProjectInfo(app, path, central, recorded, owners, out string projectInfoOwner))
                        complete = false;
                    else if (!string.IsNullOrWhiteSpace(projectInfoOwner))
                        target = new ProjectInfoReleaseTarget(central, recorded, projectInfoOwner);
                }
            }

            return complete;
        }

        private static void ReportWorksetOwners(ModelPath path, OwnershipReport owners)
        {
            IList<WorksetPreview> previews = WorksharingUtils.GetUserWorksetInfo(path);
            try
            {
                foreach (WorksetPreview preview in previews.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                    owners.AddOwner($"Рабочий набор «{preview.Name}»", preview.Owner);
            }
            finally
            {
                foreach (WorksetPreview preview in previews)
                    preview.Dispose();
            }
        }

        private static bool InspectProjectInfo(
            UIApplication app, ModelPath path, string central, string recorded, OwnershipReport owners,
            out string projectInfoOwner)
        {
            projectInfoOwner = null;
            Document document = null;
            bool openedHere = false;
            bool complete = true;
            EventHandler<DialogBoxShowingEventArgs> handler = (sender, args) => BatchOpenCommand.HandleDialog(args, null);
            app.DialogBoxShowing += handler;
            try
            {
                document = BatchOpenCommand.FindOpenWorksharingDocument(app, central, recorded);
                if (document == null)
                {
                    var existing = new HashSet<Document>(app.Application.Documents.Cast<Document>());
                    document = BatchOpenCommand.OpenWithOptions(app, path, false, WorksetMode.CloseAll, activate: false);
                    openedHere = !existing.Contains(document);
                }

                if (document == null || !document.IsWorkshared || document.IsDetached)
                    throw new InvalidOperationException("Revit не вернул подключённый документ совместной работы.");

                projectInfoOwner = ReportProjectInfoOwner(document, owners);
            }
            catch (Exception)
            {
                complete = false;
            }
            finally
            {
                app.DialogBoxShowing -= handler;
                if (openedHere && document.IsValidObject)
                {
                    try
                    {
                        if (!document.Close(false))
                            complete = false;
                    }
                    catch (Exception)
                    {
                        complete = false;
                    }
                }
            }
            return complete;
        }

        internal static CheckoutStatus GetProjectInfoOwnership(Document document, out string owner)
        {
            return GetProjectInfoOwnership(document, out owner, out _);
        }

        private static CheckoutStatus GetProjectInfoOwnership(Document document, out string owner, out WorksetId worksetId)
        {
            ProjectInfo info = document.ProjectInformation;
            if (info == null)
                throw new InvalidOperationException("В документе отсутствует элемент «Сведения о проекте».");

            worksetId = info.WorksetId;
            return WorksharingUtils.GetCheckoutStatus(document, info.Id, out owner);
        }

        private static string ReportProjectInfoOwner(Document document, OwnershipReport owners)
        {
            CheckoutStatus status = GetProjectInfoOwnership(document, out string owner, out WorksetId worksetId);
            if (status != CheckoutStatus.NotOwned)
                owners.AddOwner("Сведения о проекте", owner);

            using (WorksetTable table = document.GetWorksetTable())
            using (Workset workset = table.GetWorkset(worksetId))
            {
                if (workset != null)
                    owners.AddOwner($"Рабочий набор «{workset.Name}»", workset.Owner);
            }
            return status == CheckoutStatus.NotOwned ? null : owner;
        }
    }
}
