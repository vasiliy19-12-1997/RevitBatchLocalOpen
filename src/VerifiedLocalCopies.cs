using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Xml;

namespace RevitBatchLocalOpen
{
    internal static class VerifiedLocalCopies
    {
        private const string RecordSuffix = ".batch-local.json";
        private const string RunFolderPrefix = "Папка локальных копий — ";
        private const string CentralPrefix = "Центральная модель (";
        private const string OpenFilePrefix = "Открыт файл — ";
        private const string ConfirmedCentralPrefix = "Связь с центральной моделью подтверждена — ";
        private static readonly string RevitSession = GetProcessIdentity();

        internal static void Record(int documentId, string localPath, string sourcePath, string recordedCentral, string username,
            Func<string, string> getDriveMapping = null)
        {
            var file = new FileInfo(localPath);
            var record = new CopyRecord
            {
                LocalPath = ModelSources.ModelPathKey(localPath, getDriveMapping),
                SourcePath = ModelSources.ModelPathKey(sourcePath, getDriveMapping),
                RecordedCentral = ModelSources.ModelPathKey(recordedCentral, getDriveMapping),
                Username = username,
                RevitSession = RevitSession,
                DocumentId = documentId,
                CreationTime = file.CreationTimeUtc.Ticks,
                LastWriteTime = file.LastWriteTimeUtc.Ticks,
                Length = file.Length
            };

            var serializer = new DataContractJsonSerializer(typeof(CopyRecord));
            using (var stream = new FileStream(localPath + RecordSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                serializer.WriteObject(stream, record);
        }

        internal static bool Contains(int documentId, string localPath, string centralPath, string username,
            Func<string, string> getDriveMapping = null)
        {
            string recordPath = localPath + RecordSuffix;
            if (!File.Exists(recordPath))
                return false;

            try
            {
                CopyRecord record;
                var serializer = new DataContractJsonSerializer(typeof(CopyRecord));
                using (var stream = new FileStream(recordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    record = (CopyRecord)serializer.ReadObject(stream);

                string central = ModelSources.ModelPathKey(centralPath, getDriveMapping);
                if (record == null || central == null ||
                    !SameValue(record.Username, username) ||
                    !SameValue(record.LocalPath, ModelSources.ModelPathKey(localPath, getDriveMapping)) ||
                    !(SameValue(record.SourcePath, central) || SameValue(record.RecordedCentral, central)))
                    return false;

                var file = new FileInfo(localPath);
                if (!file.Exists || file.CreationTimeUtc.Ticks != record.CreationTime)
                    return false;

                // Edits can change the file stamp while the same Revit document is still open.
                return (record.RevitSession == RevitSession && record.DocumentId == documentId) ||
                    (file.Length == record.Length && file.LastWriteTimeUtc.Ticks == record.LastWriteTime);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is SerializationException || ex is XmlException || ex is FormatException ||
                ex is ArgumentException || ex is NotSupportedException)
            {
                return false;
            }
        }

        internal static bool HasPreviousOpenReport(string localPath, string centralPath, Func<string, string> getDriveMapping = null)
        {
            string directory = Path.GetDirectoryName(localPath);
            string reportPath = Path.Combine(directory, "Отчёт.txt");
            try
            {
                if (!File.Exists(reportPath))
                    return false;
                string[] lines = File.ReadAllLines(reportPath);
                if (!lines.Any(line => line.StartsWith(RunFolderPrefix, StringComparison.Ordinal) &&
                    ModelSources.SameModelPath(line.Substring(RunFolderPrefix.Length), directory, getDriveMapping)))
                    return false;

                string blockCentral = null;
                string blockFile = null;
                foreach (string line in lines)
                {
                    if (line.StartsWith("[", StringComparison.Ordinal))
                    {
                        blockCentral = blockFile = null;
                    }
                    else if (line.StartsWith(CentralPrefix, StringComparison.Ordinal))
                    {
                        int separator = line.IndexOf(") — ", StringComparison.Ordinal);
                        if (separator >= 0)
                            blockCentral = line.Substring(separator + 4);
                    }
                    else if (line.StartsWith(OpenFilePrefix, StringComparison.Ordinal))
                    {
                        blockFile = line.Substring(OpenFilePrefix.Length);
                        if (blockCentral != null && ModelSources.SameModelPath(blockFile, localPath, getDriveMapping) &&
                            ModelSources.SameModelPath(blockCentral, centralPath, getDriveMapping))
                            return true;
                    }
                    else if (line.StartsWith(ConfirmedCentralPrefix, StringComparison.Ordinal) &&
                        blockCentral != null && ModelSources.SameModelPath(blockFile, localPath, getDriveMapping) &&
                        ModelSources.SameModelPath(line.Substring(ConfirmedCentralPrefix.Length), centralPath, getDriveMapping))
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is FormatException || ex is NotSupportedException)
            {
                return false;
            }
            return false;
        }

        private static bool SameValue(string first, string second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        private static string GetProcessIdentity()
        {
            using (Process process = Process.GetCurrentProcess())
                return process.Id.ToString(CultureInfo.InvariantCulture) + ":" +
                    process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
        }

        [DataContract]
        private sealed class CopyRecord
        {
            [DataMember(IsRequired = true)] public string LocalPath { get; set; }
            [DataMember(IsRequired = true)] public string SourcePath { get; set; }
            [DataMember] public string RecordedCentral { get; set; }
            [DataMember(IsRequired = true)] public string Username { get; set; }
            [DataMember(IsRequired = true)] public string RevitSession { get; set; }
            [DataMember(IsRequired = true)] public int DocumentId { get; set; }
            [DataMember(IsRequired = true)] public long CreationTime { get; set; }
            [DataMember(IsRequired = true)] public long LastWriteTime { get; set; }
            [DataMember(IsRequired = true)] public long Length { get; set; }
        }
    }
}
