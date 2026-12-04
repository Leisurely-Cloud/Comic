using Comic.WinUI.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Comic.WinUI.Tests.Services;

[TestClass]
public sealed class ArchiveLaunchArgumentsTests
{
    private const string Executable = """ "C:\Program Files\Comic Downloader\Comic.WinUI.exe" """;

    [TestMethod]
    [DataRow(@"D:\书库\第二卷 试读.CBZ")]
    [DataRow(@"D:\书库\第二卷 试读.zip")]
    public void FromCommandLine_ReadsQuotedExplorerPath(string path)
    {
        Assert.AreEqual(path, ArchiveLaunchArguments.FromCommandLine($"{Executable.Trim()} \"{path}\""));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("relative.cbz")]
    [DataRow("C:relative.zip")]
    [DataRow(@"C:\书库\其他.pdf")]
    [DataRow("https://example.invalid/book.cbz")]
    [DataRow(""" "C:\first.cbz" "C:\second.zip" """)]
    public void FromCommandLine_RejectsUnsupportedOrMultipleArguments(string arguments)
    {
        Assert.IsNull(ArchiveLaunchArguments.FromCommandLine($"{Executable.Trim()} {arguments}"));
    }
}
