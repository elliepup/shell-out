using System.Text.RegularExpressions;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Copies of the folders that sequences send to PCs. They never change once they're finished, so what runs is what was saved.</summary>
public sealed partial class SavedFolders(DataFolder data)
{
    private const string Unfinished = ".new";

    public string Create()
    {
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(data.GetFolder(id) + Unfinished);
        return id;
    }

    /// <param name="path">Where the file goes in the folder, such as "x64\setup.exe".</param>
    public async Task AddFileAsync(string id, string path, Stream body, CancellationToken cancel)
    {
        var root = GetUnfinished(id);
        if (path.Split('\\').Any(p => !IsValidName(p))) throw new ServerException($"The server can't save a file named {path}.");
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await using var output = File.Create(file);
        await body.CopyToAsync(output, cancel);
    }

    public CopiedFolder Finish(string id, string name)
    {
        var root = GetUnfinished(id);
        var files = new DirectoryInfo(root).GetFiles("*", Deployer.AllFiles);
        if (files.Length == 0) throw new ServerException("That folder is empty.");
        Directory.Move(root, data.GetFolder(id));
        return new(id, name, files.Length, files.Sum(f => f.Length));
    }

    public void Discard(string id) => Directory.Delete(GetUnfinished(id), recursive: true);

    public bool Has(string id) => SequenceStep.IsFolderId(id) && Directory.Exists(data.GetFolder(id));

    private string GetUnfinished(string id) =>
        SequenceStep.IsFolderId(id) && Directory.Exists(data.GetFolder(id) + Unfinished) ? data.GetFolder(id) + Unfinished
            : throw new ServerException("The server no longer has that folder. Choose it again.");

    private static bool IsValidName(string name) => name.Trim(' ', '.') != "" && name == name.TrimEnd(' ', '.')
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !DeviceName().IsMatch(name);

    /// <summary>Windows treats these as devices, whatever comes after the dot.</summary>
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();
}
