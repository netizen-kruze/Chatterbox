using Chatterbox;
using Chatterbox.Stt;
using Xunit;

namespace Chatterbox.Tests;

// What a user shares with a support log must not name their Windows
// account, or carry another program's command line (Codex audit C21).
public class LogPrivacyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-tests-" + Guid.NewGuid().ToString("N"));

    public LogPrivacyTests()
    {
        Directory.CreateDirectory(_dir);
        ErrorLog.ProfileOverride = @"C:\Users\alex";
        ErrorLog.PathOverride = Path.Combine(_dir, "error.log");
    }

    public void Dispose()
    {
        ErrorLog.ProfileOverride = null;
        ErrorLog.PathOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void TheProfileFolderIsWrittenAsUserProfile()
    {
        Assert.Equal(@"%USERPROFILE%\AppData\Roaming\Chatterbox", ErrorLog.RedactPaths(@"C:\Users\alex\AppData\Roaming\Chatterbox"));
        Assert.Equal("%USERPROFILE%/Desktop/x", ErrorLog.RedactPaths("c:/users/ALEX/Desktop/x"));
        Assert.Equal("exe at %USERPROFILE%", ErrorLog.RedactPaths(@"exe at C:\Users\alex"));
        // Only a whole segment: another account whose name starts the same is left alone.
        Assert.Equal(@"C:\Users\alexander\x", ErrorLog.RedactPaths(@"C:\Users\alexander\x"));
        Assert.Equal("", ErrorLog.RedactPaths(null));
    }

    [Fact]
    public void ErrorLogEntriesAreRedacted()
    {
        ErrorLog.WriteNote("Test", @"could not open C:\Users\alex\Desktop\Chatterbox\Chatterbox.exe");
        var text = File.ReadAllText(ErrorLog.PathOverride!);
        Assert.Contains(@"%USERPROFILE%\Desktop\Chatterbox\Chatterbox.exe", text);
        Assert.DoesNotContain(@"Users\alex", text);
    }

    [Fact]
    public void StartupArgumentsKeepTheAppsFlagsAndCountTheRest()
    {
        Assert.Equal("(none)", BootLog.DescribeArgs(Array.Empty<string>()));
        var described = BootLog.DescribeArgs(new[]
        {
            @"C:\Steam\steamapps\common\VRChat\VRChat.exe", "--no-vr", "--profile=0", "token=secret",
            "--data-dir", @"C:\Users\alex\test-data", "--assume-vrchat-running",
        });
        Assert.Contains("(game exe: VRChat.exe)", described);
        Assert.Contains(@"--data-dir %USERPROFILE%\test-data", described);
        Assert.Contains("--assume-vrchat-running", described);
        Assert.Contains("(+3 other arguments, not logged)", described);
        Assert.DoesNotContain("secret", described);
        Assert.DoesNotContain("--no-vr", described);
    }
}
