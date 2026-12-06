using System.IO;
using Lector.App;
using Lector.Core.SentenceStudio;
using Microsoft.Win32;

internal static partial class Probe
{
    private static void VerifyExportDefaults()
    {
        var profile = Directory.CreateTempSubdirectory("LECTOR-export-defaults-");
        var path = Path.Combine(profile.FullName, "sentence-studio-export-format.txt");
        try
        {
            var type = typeof(App).Assembly.GetType("Lector.App.SentenceStudio.SentenceStudioExportDefaults", true)!;
            object Reopen() => Activator.CreateInstance(type, [profile.FullName])!;
            var defaults = Reopen();
            var french = new SentenceAnalysis("« C’étaient de\r\nces chambres de province… »") { Language = "fr" };
            SaveFileDialog Dialog(bool tree, bool pdfAvailable = true, SentenceAnalysis? analysis = null) =>
                (SaveFileDialog)type.GetMethod("CreateDialog", Hidden)!.Invoke(defaults, [analysis ?? french, tree, pdfAvailable, "Export"])!;
            string Format(SaveFileDialog dialog) => dialog.Filter.Split('|')[dialog.FilterIndex * 2 - 1];
            void Remember(string extension) => type.GetMethod("Remember", Hidden)!.Invoke(defaults, [extension]);

            var tree = Dialog(true);
            var blocks = Dialog(false);
            Require(tree.FileName == "C’étaient de ces_ST" && blocks.FileName == "C’étaient de ces_SB" &&
                tree.AddExtension && blocks.AddExtension && Format(tree) == "*.pdf" && Format(blocks) == "*.pdf",
                "The default export names or selected PDF format were incorrect.");
            Require(!File.Exists(path) && Format(Dialog(true, pdfAvailable: false)) == "*.svg",
                "Opening a dialog wrote a preference or offered an unavailable PDF as the default.");
            var shortText = new SentenceAnalysis("« J’aime ! »") { Language = "fr" };
            Require(Dialog(true, analysis: shortText).FileName == "J’aime_ST", "A short source acquired spurious words.");
            var chinese = new SentenceAnalysis("老师正在认真阅读课文。") { Language = "zh-Hans" };
            var words = Dialog(false, analysis: chinese).FileName[..^3].Split(' ');
            Require(words.Length == 3 && chinese.OriginalText.StartsWith(string.Concat(words), StringComparison.Ordinal),
                "The export name did not use the opening words of an unspaced source.");

            Remember(".emf");
            defaults = Reopen();
            Require(Format(Dialog(true)) == "*.emf" && Format(Dialog(false)) == "*.emf",
                "The last format did not survive reopening or switching views.");
            Remember(".png");
            defaults = Reopen();
            Require(Format(Dialog(true)) == "*.pdf" && !Dialog(true).Filter.Contains("*.png", StringComparison.Ordinal) &&
                Format(Dialog(false)) == "*.png",
                "Tree export failed to fall back from a remembered blocks-only PNG format.");
            Remember(".html");
            defaults = Reopen();
            Require(Format(Dialog(true, pdfAvailable: false)) == "*.html" && Format(Dialog(false)) == "*.html",
                "The HTML preference did not survive reopening or depended on the PDF export engine.");
            Console.WriteLine("Export defaults: opening source words, PDF selection, format persistence and unavailable-format fallback passed.");
        }
        finally
        {
            File.Delete(path);
            profile.Delete();
        }
    }
}
