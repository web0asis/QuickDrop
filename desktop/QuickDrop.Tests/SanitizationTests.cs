using QuickDrop.Desktop.Services;

namespace QuickDrop.Tests;

public class SanitizationTests : IDisposable
{
    private readonly string _tempDir;

    public SanitizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "QuickDrop_Sanitization_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData("CON.txt", "CON_file.txt")]
    [InlineData("prn.png", "prn_file.png")]
    [InlineData("AUX.zip", "AUX_file.zip")]
    [InlineData("NUL.dat", "NUL_file.dat")]
    [InlineData("COM1.txt", "COM1_file.txt")]
    [InlineData("LPT1.pdf", "LPT1_file.pdf")]
    public void SanitizeFileName_ReservedWindowsNames_RenamedSafely(string input, string expected)
    {
        var result = TransferManager.SanitizeFileName(input, _tempDir);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\Windows\\System32\\cmd.exe", "cmd.exe")]
    [InlineData("/var/log/syslog", "syslog")]
    [InlineData("nested/folder/document.pdf", "document.pdf")]
    public void SanitizeFileName_PathTraversal_StripsPathTraversal(string input, string expected)
    {
        var result = TransferManager.SanitizeFileName(input, _tempDir);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("photo:one*two?.jpg", "photoonetwo.jpg")]
    [InlineData("file<with>bad|chars.txt", "filewithbadchars.txt")]
    public void SanitizeFileName_InvalidChars_StripsInvalidCharacters(string input, string expected)
    {
        var result = TransferManager.SanitizeFileName(input, _tempDir);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void SanitizeFileName_ExistingCollisions_AutoDeduplicatesWithCounter()
    {
        var baseFile = Path.Combine(_tempDir, "report.pdf");
        File.WriteAllText(baseFile, "test 1");

        var second = TransferManager.SanitizeFileName("report.pdf", _tempDir);
        Assert.Equal("report (1).pdf", second);

        // Write second file to disk and test third collision
        File.WriteAllText(Path.Combine(_tempDir, second), "test 2");
        var third = TransferManager.SanitizeFileName("report.pdf", _tempDir);
        Assert.Equal("report (2).pdf", third);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
