using System.Collections.Generic;
using System.Text;

namespace RevitBatchLocalOpen
{
    internal sealed class OwnershipReport
    {
        private readonly List<string> entries = new List<string>();

        internal void AddOwner(string item, string owner)
        {
            if (string.IsNullOrWhiteSpace(owner))
                return;

            string entry = $"{item} — {owner.Trim()}";
            if (!entries.Contains(entry))
                entries.Add(entry);
        }

        internal void AppendModel(StringBuilder report, string modelName)
        {
            if (entries.Count == 0)
                return;
            if (report.Length > 0)
                report.AppendLine();
            report.AppendLine(modelName);
            foreach (string entry in entries)
                report.Append("  ").AppendLine(entry);
        }
    }
}
