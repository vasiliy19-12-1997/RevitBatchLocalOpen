using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace RevitBatchLocalOpen
{
    public sealed class BatchModelSession : IExternalApplication
    {
        private readonly Stack<string> opening = new Stack<string>();
        private static readonly Dictionary<Document, string> sources = new Dictionary<Document, string>();

        public Result OnStartup(UIControlledApplication app)
        {
            app.ControlledApplication.DocumentOpening += DocumentOpening;
            app.ControlledApplication.DocumentOpened += DocumentOpened;
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication app)
        {
            app.ControlledApplication.DocumentOpening -= DocumentOpening;
            app.ControlledApplication.DocumentOpened -= DocumentOpened;
            opening.Clear();
            sources.Clear();
            return Result.Succeeded;
        }

        internal static string GetSource(Document document)
        {
            if (!string.IsNullOrWhiteSpace(document.PathName))
                return document.PathName;
            return sources.TryGetValue(document, out string source) ? source : null;
        }

        internal static void Remember(Document document, string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return;
            foreach (Document closed in sources.Keys.Where(item => !item.IsValidObject).ToArray())
                sources.Remove(closed);
            sources[document] = source;
        }

        private void DocumentOpening(object sender, DocumentOpeningEventArgs args) => opening.Push(args.PathName);

        private void DocumentOpened(object sender, DocumentOpenedEventArgs args)
        {
            if (opening.Count == 0)
                return;
            string source = opening.Pop();
            if (args.Status != RevitAPIEventStatus.Succeeded)
                return;
            Document document = args.Document;
            if (document != null && !document.IsLinked && document.IsDetached)
                Remember(document, source);
        }
    }
}
