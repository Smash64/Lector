using System.Collections;
using System.IO;
using System.Reflection;
using Lector.App;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private static async Task VerifyArchiveStorage()
    {
        var scratch = Directory.CreateTempSubdirectory("LECTOR-StudioArchiveProbe-");
        var profile = Directory.CreateDirectory(Path.Combine(scratch.FullName, "profile")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(scratch.FullName, "migrated")).FullName;
        var assembly = typeof(App).Assembly;
        var historyType = assembly.GetType("Lector.App.SentenceStudio.SentenceStudioHistory", true)!;
        var entryType = assembly.GetType("Lector.App.ArchiveEntry", true)!;
        var history = Activator.CreateInstance(historyType, [profile])!;
        try
        {
            var shortSample = Sample("Proust-short");
            var longSample = Sample("Proust-long");
            var first = LegacyAnalysisAdapter.Convert(SourceOf(shortSample), shortSample).Analysis;
            var second = LegacyAnalysisAdapter.Convert(SourceOf(longSample), longSample).Analysis;
            await Invoke("SaveAsync", first, null);
            await Invoke("SaveAsync", second, null);
            var recents = ((IEnumerable)(await Invoke("ListRecentAsync", 1, CancellationToken.None))!).Cast<object>().ToArray();
            var initial = await Invoke("ListArchiveAsync") ?? throw new InvalidOperationException("Archive returned no snapshot.");
            var originalEntries = Items(initial, "Entries");
            Require(recents.Length == 1 && Equals(Property(recents[0], "Path"), Property(originalEntries[0], "Path")),
                "Tray history did not apply its limit in newest-first order.");
            Require(originalEntries.Length == 2 && Items(initial, "Categories").Length == 0 &&
                originalEntries.All(entry => Property(entry, "CategoryId") is null),
                "Legacy analyses did not appear in the uncategorized archive.");
            var originalPaths = originalEntries.Select(entry => (string)Property(entry, "Path")!).ToArray();
            var bytes = originalPaths.Select(File.ReadAllBytes).ToArray();
            var french = (Guid)Property((await Invoke("CreateCategoryAsync", "  法语  "))!, "Id")!;
            var quotes = (Guid)Property((await Invoke("CreateCategoryAsync", "引文"))!, "Id")!;
            await Assign([originalEntries[0]], quotes);
            await Assign(originalEntries, french);
            Require(originalPaths.Select((path, index) => File.ReadAllBytes(path).SequenceEqual(bytes[index])).All(equal => equal),
                "Assigning categories unexpectedly rewrote saved analysis files.");
            await Invoke("RenameCategoryAsync", french, "长句");
            await Invoke("SaveAsync", first with { Language = "fr-FR" }, null);

            history = Activator.CreateInstance(historyType, [profile])!;
            var reopened = (await Invoke("ListArchiveAsync"))!;
            Require(Items(reopened, "Entries").All(entry => Equals(french, Property(entry, "CategoryId"))) &&
                Items(reopened, "Categories").Any(category => Equals(french, Property(category, "Id")) &&
                    Equals("长句", Property(category, "Name"))),
                "Bulk assignment, category renaming, or membership did not survive reanalysis and reopening.");

            var locationType = assembly.GetType("Lector.App.DataDirectoryStore", true)!;
            var locations = Activator.CreateInstance(locationType, [profile, Path.Combine(scratch.FullName, "location.json")])!;
            var current = locationType.GetMethod("Read")!.Invoke(locations, null);
            var pending = locationType.GetMethod("Schedule")!.Invoke(locations, [current, target]);
            locationType.GetMethod("PreparePending")!.Invoke(locations, [pending]);
            locationType.GetMethod("ActivatePending")!.Invoke(locations, [pending]);

            history = Activator.CreateInstance(historyType, [target])!;
            var copied = (await Invoke("ListArchiveAsync"))!;
            var movedEntries = Items(copied, "Entries");
            Require(movedEntries.Length == 2 && movedEntries.All(entry => Equals(french, Property(entry, "CategoryId")) &&
                ((string)Property(entry, "Path")!).StartsWith(HistoryFolder(target) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
                "The archive categories or membership were lost during data folder migration.");
            var saved = (SentenceAnalysis)(await Invoke("ReadAsync", movedEntries[0]))!;
            Require(saved.Nodes.Count > 0, "Opening a categorized analysis lost the original structure.");
            await Invoke("DeleteCategoryAsync", french);
            var afterCategory = (await Invoke("ListArchiveAsync"))!;
            var remaining = Items(afterCategory, "Entries");
            Require(remaining.Length == 2 && remaining.All(entry => Property(entry, "CategoryId") is null) &&
                Items(afterCategory, "Categories").Length == 1, "Removing a category deleted an analysis or kept stale membership.");

            await Assign([remaining[0]], quotes);
            var restore = (SentenceAnalysis)(await Invoke("ReadAsync", remaining[0]))!;
            await Invoke("DeleteAsync", remaining[0]);
            await Invoke("SaveAsync", restore, null);
            var afterSave = (await Invoke("ListArchiveAsync"))!;
            Require(Items(afterSave, "Entries").Length == 2 &&
                Items(afterSave, "Entries").All(entry => Property(entry, "CategoryId") is null),
                "A deleted analysis regained stale category membership after it was saved again.");
            var archivePath = Path.Combine(HistoryFolder(target), "archive.json");
            const string brokenIndex = "unreadable archive";
            File.WriteAllText(archivePath, brokenIndex);
            await Invoke("DeleteAsync", Items(afterSave, "Entries")[0]);
            Require(((IEnumerable)(await Invoke("ListAsync"))!).Cast<object>().Count() == 1 &&
                File.ReadAllText(archivePath) == brokenIndex,
                "A broken archive index blocked history deletion or was silently replaced.");
            Console.WriteLine("Archive storage: legacy records, single and bulk assignment, rename, reanalysis, migration and removal passed.");
        }
        finally
        {
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (scratch.Parent?.FullName.Equals(temp, StringComparison.OrdinalIgnoreCase) == true)
                scratch.Delete(recursive: true);
        }

        async Task<object?> Invoke(string method, params object?[] arguments)
        {
            var task = (Task)historyType.GetMethod(method, Hidden | BindingFlags.Public)!.Invoke(history, arguments)!;
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }

        Task Assign(object[] entries, Guid? category)
        {
            var typed = Array.CreateInstance(entryType, entries.Length);
            Array.Copy(entries, typed, entries.Length);
            return Invoke("SetCategoryAsync", typed, category);
        }

        static object? Property(object owner, string name) => owner.GetType().GetProperty(name)!.GetValue(owner);
        static object[] Items(object owner, string name) => ((IEnumerable)Property(owner, name)!).Cast<object>().ToArray();
    }
}
