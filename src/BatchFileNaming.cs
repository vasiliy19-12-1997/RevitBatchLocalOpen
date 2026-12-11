using System;
using System.IO;
using System.Text.RegularExpressions;

namespace RevitBatchLocalOpen
{
    internal static class BatchFileNaming
    {
        private static readonly Regex DetachedSuffix = new Regex(
            @"(?:[ _-]+(?:отсоедин[её]но|отсоедин[её]нная|отсоедин[её]нный|detached)|\s*\((?:отсоедин[её]но|detached)\))+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ReservedName = new Regex(
            @"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string Suggest(string title)
        {
            string stem = WithoutRvtExtension((title ?? "").Trim());
            return DetachedSuffix.Replace(stem, "").TrimEnd();
        }

        internal static string GetTarget(string folder, string name)
        {
            string stem = WithoutRvtExtension((name ?? "").Trim());
            if (stem.Length == 0 || stem.EndsWith(".", StringComparison.Ordinal) ||
                stem.EndsWith(" ", StringComparison.Ordinal) || stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                ReservedName.IsMatch(stem))
                throw new FormatException("Введите допустимое имя файла RVT без пути.");
            return Path.Combine(ModelSources.GetFullFilePath(folder), stem + ".rvt");
        }

        private static string WithoutRvtExtension(string name) =>
            name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
    }
}
