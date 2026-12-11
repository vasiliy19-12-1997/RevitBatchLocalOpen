using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.VisualBasic.FileIO;
using FileSystem = Microsoft.VisualBasic.FileIO.FileSystem;

namespace RevitBatchLocalOpen
{
    internal static class LocalCopyCleanup
    {
        internal static void CloseCopies(
            UIApplication app, List<(SyncModel Model, Document Document, bool Recycle)> copies, StringBuilder report)
        {
            report.AppendLine();
            report.AppendLine("Закрытие моделей после синхронизации");
            Document active = app.ActiveUIDocument?.Document;
            if (copies.Any(copy => copy.Document.Equals(active) && CanClose(copy.Document)))
            {
                try
                {
                    ActivateEmptyProject(app, report);
                }
                catch (Exception ex)
                {
                    report.AppendLine("Не удалось переключиться на временный проект: " + ex.Message);
                }
            }

            foreach (var copy in copies)
            {
                string path = copy.Model.LocalPath;
                bool closed = false;
                try
                {
                    if (!CanClose(copy.Document))
                        throw new InvalidOperationException("После синхронизации появились новые несохранённые изменения или модель недоступна.");
                    if (copy.Document.Equals(app.ActiveUIDocument?.Document))
                        throw new InvalidOperationException("Revit не разрешает закрыть активный документ через API.");
                    if (!ModelSources.SameModelPath(path, copy.Document.PathName))
                        throw new InvalidOperationException("Путь к локальной копии изменился.");

                    FileInfo file = copy.Recycle ? new FileInfo(GetRecyclePath(path, copy.Model.CentralPath)) : null;
                    file?.Refresh();
                    closed = copy.Document.Close(false);
                    if (!closed)
                        throw new InvalidOperationException("Revit не подтвердил закрытие модели.");

                    report.AppendLine("Модель закрыта — " + path);
                    if (file != null)
                    {
                        RecycleClosedCopy(file);
                        report.AppendLine("Локальная копия перемещена в корзину — " + path);
                    }
                }
                catch (Exception ex)
                {
                    string status = closed ? "Локальная копия не удалена" : "Модель не закрыта";
                    report.AppendLine($"{status} — {path}. {ex.Message}");
                }
            }
        }

        private static void RecycleClosedCopy(FileInfo original)
        {
            long length = original.Length;
            DateTime written = original.LastWriteTimeUtc;
            DateTime created = original.CreationTimeUtc;
            original.Refresh();
            if (!original.Exists || original.Length != length || original.LastWriteTimeUtc != written ||
                original.CreationTimeUtc != created)
                throw new IOException("Файл изменился при закрытии.");

            FileSystem.DeleteFile(original.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        }

        private static bool CanClose(Document document) =>
            document.IsValidObject && !document.IsModified && !document.IsModifiable;

        internal static string GetRecyclePath(string localPath, string centralPath)
        {
            string path = ModelSources.GetLocalRoot(localPath);
            if (!string.Equals(Path.GetExtension(path), ".rvt", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(centralPath) || ModelSources.SameModelPath(path, centralPath))
                throw new InvalidOperationException("Для удаления нужен локальный RVT с отдельным адресом центра.");

            var file = new FileInfo(path);
            if (!file.Exists)
                throw new FileNotFoundException("Локальная копия отсутствует на диске.", path);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Файл является ссылкой.");
            for (DirectoryInfo folder = file.Directory; folder != null; folder = folder.Parent)
            {
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Путь к копии проходит через ссылку или точку подключения.");
            }
            return path;
        }

        internal static void RecycleTemporaryCopy(string localPath, string centralPath, string temporaryRoot)
        {
            string path = GetRecyclePath(localPath, centralPath);
            var folder = new FileInfo(path).Directory;
            if (!Guid.TryParseExact(folder.Name, "N", out _) ||
                !ModelSources.SameModelPath(folder.Parent?.FullName, temporaryRoot))
                throw new IOException("Папка не принадлежит временной копии этой команды.");

            var pending = new Stack<DirectoryInfo>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                foreach (FileSystemInfo item in pending.Pop().EnumerateFileSystemInfos())
                {
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("В папке временной копии обнаружена ссылка.");
                    if (item is DirectoryInfo child)
                        pending.Push(child);
                }
            }

            FileSystem.DeleteDirectory(folder.FullName, UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        }

        private static void ActivateEmptyProject(UIApplication app, StringBuilder report)
        {
            string path = Path.Combine(Path.GetTempPath(), "Временный проект RevitBatchLocalOpen-" +
                Guid.NewGuid().ToString("N") + ".rvt");
            Document empty = app.Application.NewProjectDocument(UnitSystem.Metric);
            try
            {
                empty.SaveAs(path);
            }
            finally
            {
                if (!empty.Close(false))
                    throw new InvalidOperationException("Не удалось подготовить временный проект.");
            }
            if (app.OpenAndActivateDocument(path) == null)
                throw new InvalidOperationException("Не удалось активировать временный проект.");
            report.AppendLine("Для закрытия активной копии открыт пустой временный проект — " + path);
        }
    }
}
