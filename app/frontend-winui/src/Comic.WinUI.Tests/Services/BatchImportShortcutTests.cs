using Comic.WinUI.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class BatchImportShortcutTests
{
    [TestMethod]
    [DataRow("alt + ctrl + j", "Ctrl+Alt+J", 3u, 0x4au)]
    [DataRow("Ctrl+Shift+F10", "Ctrl+Shift+F10", 6u, 0x79u)]
    [DataRow("Alt+3", "Alt+3", 1u, 0x33u)]
    public void ParsesSupportedWindowsKeyCombinations(string input, string canonical, uint modifiers, uint key)
    {
        Assert.IsTrue(BatchImportShortcut.TryParse(input, out var shortcut));
        Assert.AreEqual(modifiers, shortcut.Modifiers);
        Assert.AreEqual(key, shortcut.Key);
        Assert.AreEqual(canonical, shortcut.ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("J")]
    [DataRow("Shift+J")]
    [DataRow("Ctrl+Ctrl+J")]
    [DataRow("Win+J")]
    [DataRow("Ctrl+F13")]
    [DataRow("Ctrl++J")]
    public void RejectsInvalidCombinations(string input) =>
        Assert.IsFalse(BatchImportShortcut.TryParse(input, out _));

    [TestMethod]
    public void SavedShortcutSurvivesReloadAndCanBeCleared()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ComicHotKeyTests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new ApplicationSettingsService(directory);
            Assert.AreEqual(string.Empty, settings.BatchImportHotKey);
            settings.UpdateBatchImportHotKey("Ctrl+Alt+J");
            var restarted = new ApplicationSettingsService(directory);
            Assert.AreEqual("Ctrl+Alt+J", restarted.BatchImportHotKey);
            restarted.UpdateBatchImportHotKey(string.Empty);
            Assert.AreEqual(string.Empty, new ApplicationSettingsService(directory).BatchImportHotKey);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
