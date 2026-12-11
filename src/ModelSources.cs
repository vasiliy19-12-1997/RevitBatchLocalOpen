using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RevitBatchLocalOpen
{
    internal static class ModelSources
    {
        private const string ServerPrefix = "rsn://";
        private static readonly char[] InvalidServerSegment = Path.GetInvalidFileNameChars();
        private static readonly Regex NumberedBackup = new Regex(@"\.\d{4}\.rvt$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };

        internal static bool IsServer(string path) =>
            path.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase);

        private static bool IsModel(string path) =>
            path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase);

        internal static ModelStorage GetStorage(string path)
        {
            if (IsServer(path))
                return ModelStorage.RevitServer;
            if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
                return ModelStorage.NetworkFile;
            return ModelStorage.LocalFile;
        }

        internal static FileModelKind ClassifyFile(bool isWorkshared, bool isCentral, bool isLocal, bool isCreatedLocal)
        {
            bool isWorkingLocal = isLocal || isCreatedLocal;
            if (!isWorkshared)
                return isCentral || isWorkingLocal ? FileModelKind.UnsupportedWorkshared : FileModelKind.Standalone;
            if (isWorkingLocal)
                return isCentral ? FileModelKind.UnsupportedWorkshared : FileModelKind.WorksharingLocal;
            return isCentral ? FileModelKind.Central : FileModelKind.UnsupportedWorkshared;
        }

        internal static string NormalizeModelPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new FormatException("В файле отсутствует путь к центральной модели.");
            string path = IsServer(raw) ? NormalizeServer(raw) : GetFullFilePath(raw);
            if (!IsModel(path) || (IsServer(path) && path.IndexOf('/', ServerPrefix.Length) < 0))
                throw new FormatException("Укажите полный путь к модели RVT.");
            return path;
        }

        internal static string FileName(string path) =>
            IsServer(path) ? path.Substring(path.LastIndexOf('/') + 1) : Path.GetFileName(path);

        internal static string[] ReadLines(string text) => text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Trim('"').Trim())
            .Where(line => line.Length != 0)
            .ToArray();

        internal static async Task<SourceList> ResolveAsync(
            string[] inputs, string version, string username, CancellationToken cancellation)
        {
            var result = new SourceList();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string input in inputs)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    string path = IsServer(input) ? NormalizeServer(input) : GetFullFilePath(input);
                    string[] models;
                    if (IsServer(path))
                    {
                        models = IsModel(path) && path.IndexOf('/', ServerPrefix.Length) >= 0
                            ? new[] { path }
                            : (await ReadServerFolderAsync(path, version, username, cancellation).ConfigureAwait(false)).Models;
                    }
                    else
                    {
                        models = IsModel(path) && !Directory.Exists(path)
                            ? new[] { path }
                            : Directory.EnumerateFiles(path, "*.rvt")
                                .Where(file => IsModel(file) && !NumberedBackup.IsMatch(file))
                                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
                    }

                    if (models.Length == 0)
                        result.Issues.Add(input + " — в папке нет моделей RVT.");
                    result.Models.AddRange(models.Where(seen.Add));
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested &&
                    (ex is ArgumentException || ex is FormatException || ex is IOException ||
                     ex is UnauthorizedAccessException || ex is HttpRequestException ||
                     ex is OperationCanceledException || ex is SerializationException ||
                     ex is System.Xml.XmlException || ex is NotSupportedException))
                {
                    result.Issues.Add(input + " — " + ex.Message);
                }
            }

            return result;
        }

        internal static string GetFullFilePath(string raw)
        {
            string path = raw.Replace('/', '\\');
            bool drive = path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\';
            bool unc = path.StartsWith(@"\\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
                path.Substring(2).Split('\\').Take(2).Count(part => part.Length != 0) == 2;
            if (!drive && !unc)
                throw new FormatException(@"Укажите полный путь к диску или сетевой папке \\сервер\ресурс.");
            return Path.GetFullPath(path);
        }

        internal static string GetLocalRoot(string raw)
        {
            string path = GetFullFilePath(raw);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed)
                throw new FormatException("Выберите папку для копий на локальном диске.");
            return path;
        }

        internal static bool SameModelPath(string first, string second, Func<string, string> getDriveMapping = null)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;
            if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
                return true;

            return string.Equals(ModelPathKey(first, getDriveMapping), ModelPathKey(second, getDriveMapping),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static string ModelPathKey(string path, Func<string, string> getDriveMapping = null)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            return IsServer(path) ? NormalizeServer(path) : ExpandMappedDrive(GetFullFilePath(path), getDriveMapping ?? GetDriveMapping);
        }

        private static string ExpandMappedDrive(string path, Func<string, string> getDriveMapping)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return path;

            string remote = getDriveMapping(path.Substring(0, 2));
            return !string.IsNullOrEmpty(remote) && remote.StartsWith(@"\\", StringComparison.Ordinal)
                ? GetFullFilePath(remote.TrimEnd('\\') + path.Substring(2))
                : path;
        }

        private static string GetDriveMapping(string drive)
        {
            const int moreData = 234;
            int size = 512;
            var buffer = new StringBuilder(size);
            int result = WNetGetConnection(drive, buffer, ref size);
            if (result == moreData && size > buffer.Capacity && size <= 32768)
            {
                buffer = new StringBuilder(size);
                result = WNetGetConnection(drive, buffer, ref size);
            }
            return result == 0 ? buffer.ToString() : null;
        }

        [DllImport("mpr.dll", EntryPoint = "WNetGetConnectionW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

        internal static string NormalizeServer(string input)
        {
            string[] parts = input.Substring(ServerPrefix.Length).Replace('\\', '/').Split('/');
            if (Uri.CheckHostName(parts[0]) == UriHostNameType.Unknown ||
                parts.Skip(1).Any(part => part == "." || part == ".." || part.IndexOfAny(InvalidServerSegment) >= 0))
                throw new FormatException("Укажите путь Revit Server в формате RSN://сервер/папка/модель.rvt.");
            return ServerPrefix + string.Join("/", parts.Where(part => part.Length > 0));
        }

        internal static Uri ServerContentsAddress(string folder, string version)
        {
            string[] parts = folder.Substring(ServerPrefix.Length).Split('/');
            string restPath = parts.Length == 1 ? "|" : string.Join("|", parts.Skip(1).Select(Uri.EscapeDataString));
            return new Uri("http://" + parts[0] + "/RevitServerAdminRESTService" + version +
                "/AdminRESTService.svc/" + restPath + "/contents");
        }

        internal static async Task<ServerFolder> ReadServerFolderAsync(
            string folder, string version, string username, CancellationToken cancellation)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, ServerContentsAddress(folder, version)))
            {
                request.Headers.TryAddWithoutValidation("User-Name", username);
                request.Headers.TryAddWithoutValidation("User-Machine-Name", Environment.MachineName);
                request.Headers.TryAddWithoutValidation("Operation-GUID", Guid.NewGuid().ToString());
                using (HttpResponseMessage response = await Client.SendAsync(request, cancellation).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    using (Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        return ReadServerContents(body, folder);
                }
            }
        }

        internal static ServerFolder ReadServerContents(Stream body, string folder)
        {
            var serializer = new DataContractJsonSerializer(typeof(FolderContents));
            var contents = (FolderContents)serializer.ReadObject(body);
            if (contents?.Models == null)
                throw new SerializationException("Revit Server вернул список без раздела Models.");
            return new ServerFolder(
                GetServerPaths(contents.Folders ?? Array.Empty<ServerItem>(), folder),
                GetServerPaths(contents.Models.Where(item => item?.Name != null && IsModel(item.Name)), folder));
        }

        private static string[] GetServerPaths(IEnumerable<ServerItem> items, string folder) =>
            items.Select(item => item?.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
                    name.IndexOfAny(InvalidServerSegment) < 0)
                .Select(name => folder + "/" + name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        [DataContract]
        private sealed class FolderContents
        {
            [DataMember]
            public ServerItem[] Models { get; set; }

            [DataMember]
            public ServerItem[] Folders { get; set; }
        }

        [DataContract]
        private sealed class ServerItem
        {
            [DataMember]
            public string Name { get; set; }
        }
    }

    internal sealed class ServerFolder
    {
        internal ServerFolder(string[] folders, string[] models)
        {
            Folders = folders;
            Models = models;
        }

        internal string[] Folders { get; }
        internal string[] Models { get; }
    }

    internal enum ModelStorage
    {
        RevitServer,
        NetworkFile,
        LocalFile
    }

    internal enum FileModelKind
    {
        Standalone,
        Central,
        WorksharingLocal,
        UnsupportedWorkshared
    }

    internal sealed class SourceList
    {
        internal List<string> Models { get; } = new List<string>();
        internal List<string> Issues { get; } = new List<string>();
    }
}
