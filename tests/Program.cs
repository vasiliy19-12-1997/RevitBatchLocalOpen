using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace RevitBatchLocalOpen.Tests
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                CheckPaths();
                CheckModelKinds();
                CheckBatchExpansion();
                CheckServerResponse();
                CheckDialogChoices();
                CheckBuildAndWindow(args[0]);
                CheckServerBrowser();
                CheckSyncSelection();
                CheckVerifiedLocalCopies();
                CheckNetworkPathAliases();
                CheckLegacyLocalReportAndCleanup();
                CheckOwnershipSelection(args[0]);
                CheckOwnershipReport();
                CheckProjectInfoRelease();
                CheckCentralSaveNames();
                CheckOpenModelList();
                Console.WriteLine("Passed 16 checks for Revit " + args[0] + ".");
                if (args.Length > 1)
                    CheckLiveSyncAssembly(args[1]);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static void CheckPaths()
        {
            Assert(ModelSources.ReadLines(" \"W:\\Models\\A.rvt\" \r\n\nrsn://Host/B.rvt")
                .SequenceEqual(new[] { @"W:\Models\A.rvt", "rsn://Host/B.rvt" }), "Multiline paths.");
            Assert(ModelSources.GetFullFilePath("//bim/share/Project/../A.rvt") == @"\\bim\share\A.rvt",
                "UNC path canonicalization.");
            Assert(ModelSources.NormalizeServer(@"RSN://Host\Проект\АР.rvt") == "rsn://Host/Проект/АР.rvt",
                "Server path canonicalization.");
            Assert(ModelSources.FileName("rsn://Host/Проект/АР.rvt") == "АР.rvt", "Server file name.");
            Throws<FormatException>(() => ModelSources.GetFullFilePath(@"W:Models\A.rvt"));
            Throws<FormatException>(() => ModelSources.GetFullFilePath(@"\\?\C:\A.rvt"));
            Throws<FormatException>(() => ModelSources.GetLocalRoot(@"\\bim\share"));
            Throws<FormatException>(() => ModelSources.NormalizeServer("rsn://Host/../A.rvt"));
            Assert(ModelSources.NormalizeModelPath(@"RSN://Host\Проект\АР.rvt") == "rsn://Host/Проект/АР.rvt",
                "Server central path read from a local model.");
            Assert(ModelSources.NormalizeModelPath(@"\\Bim\Share\АР.rvt") == @"\\Bim\Share\АР.rvt",
                "Network central path read from a local model.");
            Assert(ModelSources.NormalizeModelPath(@"C:\Model\Central.rvt") == @"C:\Model\Central.rvt",
                "Disk central path read from a local model.");
            Throws<FormatException>(() => ModelSources.NormalizeModelPath("rsn://Host.rvt"));
            Throws<FormatException>(() => ModelSources.NormalizeModelPath("rsn://Host/Folder"));
            Throws<FormatException>(() => ModelSources.NormalizeModelPath(null));
        }

        private static void CheckModelKinds()
        {
            Assert(ModelSources.GetStorage("rsn://Host/A.rvt") == ModelStorage.RevitServer, "Server storage.");
            Assert(ModelSources.GetStorage(@"\\bim\share\A.rvt") == ModelStorage.NetworkFile, "UNC storage.");
            string localPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "A.rvt");
            Assert(ModelSources.GetStorage(localPath) == ModelStorage.LocalFile, "Local disk storage.");

            Assert(ModelSources.ClassifyFile(false, false, false, false) == FileModelKind.Standalone,
                "Standalone RVT opens directly.");
            Assert(ModelSources.ClassifyFile(true, true, false, false) == FileModelKind.Central,
                "Central file is eligible for a fresh local.");
            Assert(ModelSources.ClassifyFile(true, false, true, false) == FileModelKind.WorksharingLocal,
                "Existing local refers to its central.");
            Assert(ModelSources.ClassifyFile(true, false, false, true) == FileModelKind.WorksharingLocal,
                "Recognize a server local that has not been saved by Revit yet.");
            Assert(ModelSources.ClassifyFile(true, false, false, false) == FileModelKind.UnsupportedWorkshared,
                "Unidentified workshared file cannot fall back to direct opening.");
            Assert(ModelSources.ClassifyFile(true, true, true, false) == FileModelKind.UnsupportedWorkshared,
                "Conflicting metadata cannot open a central directly.");
            Assert(ModelSources.ClassifyFile(false, true, false, false) == FileModelKind.UnsupportedWorkshared,
                "A central flag prevents direct opening even if the worksharing flag is missing.");
        }

        private static void CheckBatchExpansion()
        {
            string root = Path.Combine(Path.GetTempPath(), "RevitBatchLocalOpen.Tests-" + Guid.NewGuid().ToString("N"));
            string first = Path.Combine(root, "A.rvt");
            string second = Path.Combine(root, "B.rvt");
            string backup = Path.Combine(root, "B.0001.rvt");
            Directory.CreateDirectory(root);
            try
            {
                foreach (string file in new[] { first, second, backup })
                    File.WriteAllText(file, string.Empty);
                SourceList result = ModelSources.ResolveAsync(new[]
                {
                    "rsn://Host/../Bad.rvt", first, root, first.ToUpperInvariant(),
                    @"RSN://Host\Проект\АР.rvt"
                }, "2024", "tester", CancellationToken.None).GetAwaiter().GetResult();

                Assert(result.Issues.Count == 1, "Invalid source reported and remaining list processed.");
                Assert(result.Models.SequenceEqual(new[] { first, second, "rsn://Host/Проект/АР.rvt" }),
                    "Folder expansion skips backups and deduplicates mixed inputs.");
            }
            finally
            {
                File.Delete(first);
                File.Delete(second);
                File.Delete(backup);
                Directory.Delete(root);
            }
        }

        private static void CheckServerResponse()
        {
            const string folder = "rsn://BIM/Проект A/РД";
            string address = Uri.UnescapeDataString(ModelSources.ServerContentsAddress(folder, "2022").AbsolutePath);
            Assert(address == "/RevitServerAdminRESTService2022/AdminRESTService.svc/Проект A|РД/contents",
                "Server REST folder address.");
            Assert(Uri.UnescapeDataString(ModelSources.ServerContentsAddress("rsn://BIM", "2024").AbsolutePath)
                .EndsWith("/|/contents", StringComparison.Ordinal), "Server REST root address.");
            const string json = "{\"Models\":[{\"Name\":\"Ядро.rvt\"},{\"Name\":\"А.АР.RVT\"}," +
                "{\"Name\":\"Other.txt\"},{\"Name\":\"unexpected/Path.rvt\"},{\"Name\":\"а.ар.rvt\"}]," +
                "\"Folders\":[{\"Name\":\"Nested\"},{\"Name\":\"Архитектура\"},{\"Name\":\"..\"},{\"Name\":\"Bad/Path\"}]}";
            using (var input = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                ServerFolder contents = ModelSources.ReadServerContents(input, folder);
                Assert(contents.Models.SequenceEqual(new[]
                    { folder + "/А.АР.RVT", folder + "/Ядро.rvt" }), "Server response models.");
                Assert(contents.Folders.SequenceEqual(new[]
                    { folder + "/Nested", folder + "/Архитектура" }), "Server response folders.");
            }
        }

        private static void CheckDialogChoices()
        {
            int[] expected = { 1, 2, 3, 2, 7, 2, 2, 0 };
            for (int style = 0; style < expected.Length; style++)
                Assert(DialogPolicy.MessageBoxResult(style | 0x120) == expected[style],
                    "Valid standard result for MessageBox style " + style + ".");
            Assert(DialogPolicy.IgnoreUnresolvedReferences == 1002, "Continue opening with unresolved links.");
        }

        private static void CheckBuildAndWindow(string year)
        {
            var api = typeof(ModelSources).Assembly.GetReferencedAssemblies().Single(item => item.Name == "RevitAPI");
            Assert(api.Version.Major == int.Parse(year) - 2000, "Assembly references the requested Revit API.");
            var window = new BatchWindow(year, "tester", () => new[] { "BIM" }, () => null);
            try
            {
                var folder = (TextBox)window.FindName("LocalFolder");
                Assert(folder.Text.EndsWith(@"RevitBatchLocalOpen\" + year, StringComparison.Ordinal),
                    "WPF window loads and sets the local copy folder.");
                var modes = (ComboBox)window.FindName("WorksetOptions");
                Assert(modes.Items.Count == 3 && Equals(modes.SelectedValue, WorksetMode.CloseAll),
                    "Existing close-all behavior is available and remains the default.");
                modes.SelectedValue = WorksetMode.OpenAll;
                Assert(Equals(modes.SelectedValue, WorksetMode.OpenAll), "Open-all mode is selectable.");
                modes.SelectedValue = WorksetMode.LastViewed;
                Assert(Equals(modes.SelectedValue, WorksetMode.LastViewed), "Last-viewed mode is selectable.");
                var transmitted = (CheckBox)window.FindName("TransmittedCopies");
                Assert(!window.OpenTransmittedCopies,
                    "Opening a transmitted model as a detached copy requires an explicit choice.");
                transmitted.IsChecked = true;
                Assert(window.OpenTransmittedCopies, "The transmitted-copy option can be enabled.");
                var audit = (CheckBox)window.FindName("AuditModels");
                Assert(!window.OpenWithAudit, "The batch opens without audit by default.");
                audit.IsChecked = true;
                Assert(window.OpenWithAudit && window.OpenTransmittedCopies,
                    "Audit can be combined with detached copies of transmitted models.");
                audit.IsChecked = false;
                Assert(!window.OpenWithAudit, "Audit can be turned off before opening.");
                window.AddSources(new[] { @"C:\Test\A.rvt", @"\\bim\share\Project", "rsn://BIM/Project/B.rvt" });
                window.AddSources(new[] { @"c:\TEST\a.rvt", @"C:\Test\C.rvt" });
                var modelPaths = (TextBox)window.FindName("ModelPaths");
                Assert(ModelSources.ReadLines(modelPaths.Text).SequenceEqual(new[]
                    { @"C:\Test\A.rvt", @"\\bim\share\Project", "rsn://BIM/Project/B.rvt", @"C:\Test\C.rvt" }),
                    "Browser selections populate the same batch with case-insensitive deduplication.");
            }
            finally
            {
                window.Close();
            }
        }

        private static void CheckServerBrowser()
        {
            const string root = "rsn://BIM";
            const string folder = root + "/Проект";
            var window = new ServerBrowserWindow(new[] { "BIM", "bim", "bad/name" }, null,
                (path, token) => Task.FromResult(path == root
                    ? new ServerFolder(new[] { folder }, Array.Empty<string>())
                    : new ServerFolder(Array.Empty<string>(), new[] { folder + "/АР.rvt", folder + "/КР.rvt" })));
            try
            {
                var entries = (ListView)window.FindName("Entries");
                var addModels = (Button)window.FindName("AddModelsButton");
                var addFolder = (Button)window.FindName("AddFolderButton");
                Assert(entries.Items.Count == 1 && !addModels.IsEnabled && !addFolder.IsEnabled,
                    "Server list deduplicates configured hosts and has no batch action.");

                window.NavigateAsync(root).GetAwaiter().GetResult();
                Assert(entries.Items.Count == 1 && !addFolder.IsEnabled,
                    "A container with only subfolders shows its children.");

                window.NavigateAsync(folder).GetAwaiter().GetResult();
                Assert(window.CurrentFolder == folder && entries.Items.Count == 2 && addFolder.IsEnabled,
                    "All-models action is available in a populated folder.");
                entries.SelectAll();
                Assert(entries.SelectedItems.Count == 2 && addModels.IsEnabled, "Several models are selectable.");

                window.NavigateAsync(null).GetAwaiter().GetResult();
                Assert(entries.Items.Count == 1 && !addModels.IsEnabled && !addFolder.IsEnabled,
                    "Returning to the server list clears the previous selection.");
            }
            finally
            {
                window.Close();
            }
        }

        private static void CheckSyncSelection()
        {
            foreach (bool compact in new[] { false, true })
            {
                var first = new SyncModel("АР", @"C:\Temp\АР.rvt", "rsn://BIM/Проект/АР.rvt", null);
                var second = new SyncModel("КР", @"C:\Temp\КР.rvt", @"\\BIM\Share\КР.rvt", null);
                var unavailable = new SyncModel("RVT", @"C:\Temp\RVT.rvt", null, "Совместная работа отключена.");
                var window = new BatchSyncWindow(new[] { first, second, unavailable }, compact);
                try
                {
                    var start = (Button)window.FindName("StartButton");
                    var selectAll = (Button)window.FindName("SelectAllButton");
                    var clear = (Button)window.FindName("ClearButton");
                    Assert(!start.IsEnabled && window.SelectedModels.Length == 0,
                        "Synchronization requires the user to select documents.");
                    var closeModels = (CheckBox)window.FindName("CloseModels");
                    var deleteCopies = (CheckBox)window.FindName("DeleteCopies");
                    Assert(!window.CloseAfterSync && !window.DeleteLocalCopies,
                        "The default is to leave synchronized copies open and keep their files.");
                    closeModels.IsChecked = true;
                    Assert(window.CloseAfterSync && !window.DeleteLocalCopies,
                        "Closing can be requested while keeping the files.");
                    closeModels.IsChecked = false;
                    deleteCopies.IsChecked = true;
                    Assert(!window.CloseAfterSync && window.DeleteLocalCopies,
                        "The delete choice is independent of the close checkbox.");
                    Assert((string)start.Content == (compact ? "Сжать и синхронизировать" : "Синхронизировать"),
                        "The button shows the selected synchronization mode.");
                    selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert(start.IsEnabled && window.SelectedModels.SequenceEqual(new[] { first, second }),
                        "Select all includes only eligible local copies.");
                    first.IsSelected = false;
                    Assert(window.SelectedModels.SequenceEqual(new[] { second }), "Unchecking a model removes it from the batch.");
                    clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert(!start.IsEnabled, "Clearing the selection disables the action.");
                }
                finally
                {
                    window.Close();
                }
            }
        }

        private static void CheckVerifiedLocalCopies()
        {
            const int openedDocument = 18;
            const string central = @"\\BIM\Share\АР.rvt";
            const string source = @"R:\АР.rvt";
            const string username = "Tester";
            string directory = Path.Combine(Path.GetTempPath(), "RevitBatchLocalOpen.Tests-" + Guid.NewGuid().ToString("N"));
            string local = Path.Combine(directory, "001_АР.rvt");
            string record = local + ".batch-local.json";
            Func<string, string> mapping = drive =>
                string.Equals(drive, "R:", StringComparison.OrdinalIgnoreCase) ? @"\\BIM\Share" : null;
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(local, "test local");
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, central, username),
                    "A file without a creation record cannot be verified.");
                VerifiedLocalCopies.Record(openedDocument, local, source, @"\\Aliases\Share\АР.rvt", username, mapping);
                Assert(File.Exists(record), "The creation record is stored beside the generated local.");
                Assert(VerifiedLocalCopies.Contains(openedDocument, local.ToUpperInvariant(), central, "tester"),
                    "A fresh local can be used before its file header is updated.");
                Assert(VerifiedLocalCopies.Contains(19, local, central, username),
                    "An unchanged local can be verified without depending on the open document identity.");
                Assert(VerifiedLocalCopies.Contains(openedDocument, local, source, username, mapping),
                    "A verified local is recognized if Revit reports a mapped central.");
                Assert(VerifiedLocalCopies.Contains(openedDocument, local, @"\\Aliases\Share\АР.rvt", username),
                    "Revit may report the central address saved in the source file.");
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, source, username,
                        drive => drive == "R:" ? @"\\BIM\DifferentShare" : null),
                    "Remapping the drive does not authorize syncing to another share.");
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, @"\\BIM\Share\КР.rvt", username),
                    "Changing the central model invalidates verification.");
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, central, "OtherUser"),
                    "Changing the current Revit user invalidates verification.");

                File.AppendAllText(local, " saved edits");
                Assert(VerifiedLocalCopies.Contains(openedDocument, local, central, username),
                    "A save in the same live document does not erase its creation record.");
                Assert(!VerifiedLocalCopies.Contains(19, local, central, username),
                    "A changed file in another document instance must pass the ordinary Revit metadata check.");
                File.SetCreationTimeUtc(local, File.GetCreationTimeUtc(local).AddDays(-1));
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, central, username),
                    "A replacement file cannot inherit a live document's creation record.");
                File.WriteAllText(record, "corrupt record");
                Assert(!VerifiedLocalCopies.Contains(openedDocument, local, central, username),
                    "An invalid creation record is ignored.");
            }
            finally
            {
                File.Delete(record);
                File.Delete(local);
                Directory.Delete(directory);
            }
        }

        private static void CheckNetworkPathAliases()
        {
            Func<string, string> mapping = drive =>
                drive.Equals("R:", StringComparison.OrdinalIgnoreCase) ? @"\\FileServer\BIM\Projects\" : null;
            Assert(ModelSources.SameModelPath(@"R:\Проект\АР.rvt", @"\\fileserver\BIM\Projects\Проект\АР.rvt", mapping),
                "The mapped drive and UNC path identify the same model.");
            Assert(!ModelSources.SameModelPath(@"R:\Проект\АР.rvt", @"\\fileserver\BIM\Other\Проект\АР.rvt", mapping),
                "An equally named model on a different directory is not equivalent.");
            Assert(!ModelSources.SameModelPath(@"Z:\Проект\АР.rvt", @"\\fileserver\BIM\Projects\Проект\АР.rvt", mapping),
                "An unknown mapping is not guessed.");
            Assert(!ModelSources.SameModelPath("rsn://fileserver/BIM/АР.rvt", @"\\fileserver\BIM\АР.rvt", mapping),
                "Revit Server paths remain distinct from Windows file paths.");
        }

        private static void CheckLegacyLocalReportAndCleanup()
        {
            string directory = Path.Combine(Path.GetTempPath(), "RevitBatchLocalOpen.Tests-" + Guid.NewGuid().ToString("N"));
            string local = Path.Combine(directory, "001_АР.rvt");
            string report = Path.Combine(directory, "Отчёт.txt");
            const string central = @"\\BIM\Share\АР.rvt";
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(local, "test local");
                File.WriteAllLines(report, new[]
                {
                    "Папка локальных копий — " + directory,
                    "[1/2] R:\\АР.rvt",
                    "Центральная модель (сетевой файл) — R:\\АР.rvt",
                    "Открыт файл — " + local,
                    "[2/2] R:\\КР.rvt",
                    "Центральная модель (сетевой файл) — R:\\КР.rvt",
                    "Создание новой локальной копии — ошибка"
                });
                Func<string, string> mapping = drive => drive == "R:" ? @"\\BIM\Share" : null;
                Assert(VerifiedLocalCopies.HasPreviousOpenReport(local, central, mapping),
                    "An older successful run recognizes its local without the JSON record.");
                Assert(!VerifiedLocalCopies.HasPreviousOpenReport(local, @"\\BIM\Share\КР.rvt", mapping),
                    "A different block's central cannot verify the local.");
                Assert(!VerifiedLocalCopies.HasPreviousOpenReport(Path.Combine(directory, "002_КР.rvt"),
                        @"\\BIM\Share\КР.rvt", mapping),
                    "A failed open does not verify a local.");
                Assert(LocalCopyCleanup.GetRecyclePath(local, central) == local,
                    "A distinct file on the local disk is eligible for cleanup.");
                Throws<InvalidOperationException>(() => LocalCopyCleanup.GetRecyclePath(local, local));
                Throws<FormatException>(() => LocalCopyCleanup.GetRecyclePath(@"\\BIM\Share\copy.rvt", central));
            }
            finally
            {
                File.Delete(report);
                File.Delete(local);
                Directory.Delete(directory);
            }
        }

        private static void CheckLiveSyncAssembly(string path)
        {
            Assembly live = Assembly.LoadFrom(Path.GetFullPath(path));
            Assert(live.GetName().Name == "RevitBatchLiveSyncClose" && live != typeof(BatchSyncWindow).Assembly,
                "The running session can load the update as a separate assembly.");
            Type row = live.GetType("RevitBatchLocalOpen.SyncModel", throwOnError: true);
            Type windowType = live.GetType("RevitBatchLocalOpen.BatchSyncWindow", throwOnError: true);
            var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { Array.CreateInstance(row, 0), false }, culture: null);
            try
            {
                var checkbox = (CheckBox)window.FindName("DeleteCopies");
                var close = (CheckBox)window.FindName("CloseModels");
                Assert(checkbox.IsChecked == false && close.IsChecked == false,
                    "The separately loaded assembly resolves its own updated window.");
            }
            finally
            {
                window.Close();
            }
            Console.WriteLine("Live sync assembly and WPF resources verified.");
        }

        private static void CheckOwnershipSelection(string year)
        {
            var window = new BatchWindow(year, "tester", () => new[] { "BIM" }, () => null, inspectOwners: true);
            try
            {
                var openSettings = (StackPanel)window.FindName("OpenSettings");
                var projectInfo = (CheckBox)window.FindName("ProjectInfoOwners");
                var start = (Button)window.FindName("StartButton");
                Assert(openSettings.Visibility == Visibility.Collapsed && projectInfo.Visibility == Visibility.Visible,
                    "The ownership command has a source picker without copy or audit controls.");
                Assert(Equals(start.Content, "Показать владельцев") && !window.CheckProjectInfoOwners,
                    "Workset owners are available without asking Revit to load documents by default.");
                projectInfo.IsChecked = true;
                Assert(window.CheckProjectInfoOwners, "The user can opt into reading the project information element.");
            }
            finally
            {
                window.Close();
            }
        }

        private static void CheckOwnershipReport()
        {
            var report = new StringBuilder();
            var empty = new OwnershipReport();
            empty.AddOwner("Свободный набор", null);
            empty.AddOwner("Сведения о проекте", " ");
            empty.AppendModel(report, "Свободная.rvt");
            Assert(report.Length == 0, "A model without a known owner is omitted from the report.");

            var occupied = new OwnershipReport();
            occupied.AddOwner("Рабочий набор «АР»", "Иванов");
            occupied.AddOwner("Рабочий набор «АР»", " Иванов ");
            occupied.AddOwner("Сведения о проекте", "Петрова");
            occupied.AddOwner("Рабочий набор «Ссылки»", string.Empty);
            occupied.AppendModel(report, "Корпус.rvt");
            Assert(report.ToString().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries)
                .SequenceEqual(new[]
                {
                    "Корпус.rvt",
                    "  Рабочий набор «АР» — Иванов",
                    "  Сведения о проекте — Петрова"
                }), "Only distinct entries with named owners appear under the model name.");
        }

        private static void CheckProjectInfoRelease()
        {
            var first = new ProjectInfoReleaseTarget(@"\\BIM\Share\АР.rvt", null, " Иванов ");
            var second = new ProjectInfoReleaseTarget("rsn://bim/Project/КР.rvt", null, "Петрова");
            Assert(first.IsOwnedBy("иванов") && !first.IsOwnedBy(null) && !second.IsOwnedBy("иванов"),
                "Only models of the matching session username are eligible for release.");

            string directory = Path.Combine(Path.GetTempPath(), "RevitBatchLocalOpen.Tests-" + Guid.NewGuid().ToString("N"));
            string local = Path.Combine(directory, "Local.rvt");
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(local, "test local");
                Throws<IOException>(() => LocalCopyCleanup.RecycleTemporaryCopy(local, first.Central, Path.GetTempPath()));
                Assert(File.Exists(local), "An RVT outside a generated temporary directory is preserved.");
            }
            finally
            {
                File.Delete(local);
                Directory.Delete(directory);
            }
        }

        private static void CheckCentralSaveNames()
        {
            const string model = "SKUG-26_PD_AR_PL_K1";
            Assert(BatchFileNaming.Suggest(model + "_отсоединено.rvt") == model &&
                BatchFileNaming.Suggest(model + " (Detached).RVT") == model,
                "English and Russian detached suffixes are removed from the proposed name.");
            Assert(BatchFileNaming.Suggest("Core-detached-zone.rvt") == "Core-detached-zone" &&
                BatchFileNaming.Suggest(null) == string.Empty,
                "Meaningful parts of the name stay intact and unavailable titles require input.");
            Assert(BatchFileNaming.GetTarget(@"\\bim\projects\RVT", model + ".RVT") ==
                @"\\bim\projects\RVT\SKUG-26_PD_AR_PL_K1.rvt", "The target is one RVT in the selected UNC directory.");
            Throws<FormatException>(() => BatchFileNaming.GetTarget(@"C:\RVT", @"..\АР"));
            Throws<FormatException>(() => BatchFileNaming.GetTarget(@"C:\RVT", "NUL.rvt"));
            Throws<FormatException>(() => BatchFileNaming.GetTarget(@"C:\RVT", "АР..rvt"));
        }

        private static void CheckOpenModelList()
        {
            ProjectBatchRow[] rows = Enumerable.Range(1, 8)
                .Select(index => new ProjectBatchRow("Корпус " + index, details: null)).ToArray();
            rows[6].Status = "Список площадок недоступен.";
            rows[6].SelectedSite = new ProjectChoice("Активная площадка", null);
            rows[6].Sites = new[] { rows[6].SelectedSite };
            rows[7].CanSelect = false;
            rows[7].Status = "Для сохранения нужно отсоединить модель.";
            var window = new BatchProjectWindow(rows, saveAsCentral: true, isValidSiteName: name => true);
            try
            {
                var list = (ListBox)window.FindName("Models");
                var summary = (TextBlock)window.FindName("SelectionSummary");
                Assert(list.Items.Count == 8 && list.Items.Contains(rows[7]) &&
                    summary.Text == "Открыто моделей: 8 · Доступно для команды: 7",
                    "Every open project is visible, including rows unavailable for the selected operation.");
                var clear = (Button)window.FindName("ClearSelectionButton");
                clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(!rows.Any(row => row.IsSelected), "Clear selection deselects all projects.");
                var selectAll = (Button)window.FindName("SelectAllButton");
                selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(rows.Count(row => row.IsSelected) == 7 && rows[6].IsSelected && !rows[7].IsSelected,
                    "Select all includes the active-site fallback and excludes the unavailable project.");
            }
            finally
            {
                window.Close();
            }
        }

        private static void Throws<T>(Action action) where T : Exception
        {
            try
            {
                action();
            }
            catch (T)
            {
                return;
            }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }
    }
}
