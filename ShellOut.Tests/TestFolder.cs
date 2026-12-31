namespace ShellOut.Tests;

internal static class TestFolder
{
    /// <summary>Windows can keep a program's file locked for a moment after the program has ended.</summary>
    public static void DeleteWhenUnlocked(this DirectoryInfo folder)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                folder.Delete(recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 100)
            {
                Thread.Sleep(100);
            }
        }
    }
}
