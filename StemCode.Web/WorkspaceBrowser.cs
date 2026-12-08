namespace StemCode.Web;

public sealed class WorkspaceBrowser
{
    private readonly string[] _roots;

    public WorkspaceBrowser(IConfiguration configuration)
    {
        string configured = configuration["STEMCODE_WORKSPACE_ROOTS"]
            ?? configuration["StemCodeWeb:WorkspaceRoots"]
            ?? (OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.CurrentDirectory)! : "/workspaces");

        _roots = configured.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Where(Directory.Exists)
            .Distinct(PathComparer)
            .ToArray();

        if (_roots.Length == 0)
        {
            string fallback = Path.GetFullPath(Environment.CurrentDirectory);
            Directory.CreateDirectory(fallback);
            _roots = [fallback];
        }
    }

    public IReadOnlyList<DirectoryEntry> Roots => _roots
        .Select(path => new DirectoryEntry(new DirectoryInfo(path).Name.Length == 0 ? path : new DirectoryInfo(path).Name, path, true))
        .ToArray();

    public bool IsAllowed(string path)
    {
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { return false; }
        return _roots.Any(root => fullPath.Equals(root, PathComparison) || fullPath.StartsWith(WithSeparator(root), PathComparison));
    }

    public DirectoryListing List(string? requestedPath, bool showHidden)
    {
        string path = string.IsNullOrWhiteSpace(requestedPath) ? _roots[0] : Path.GetFullPath(requestedPath);
        if (!IsAllowed(path) || !Directory.Exists(path)) throw new UnauthorizedAccessException("That directory is outside the configured workspace roots.");

        DirectoryInfo directory = new(path);
        List<DirectoryEntry> entries = [];
        try
        {
            entries = directory.EnumerateDirectories()
                .Where(item => showHidden || !IsHidden(item))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => new DirectoryEntry(item.Name, item.FullName, true))
                .ToList();
        }
        catch (UnauthorizedAccessException) { }

        string? parent = directory.Parent is { } candidate && IsAllowed(candidate.FullName) ? candidate.FullName : null;
        return new DirectoryListing(directory.FullName, parent, entries);
    }

    public string ValidateSelection(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!IsAllowed(fullPath) || !Directory.Exists(fullPath))
            throw new UnauthorizedAccessException("Select an existing directory inside an allowed server workspace root.");
        return fullPath;
    }

    public DirectoryEntry CreateDirectory(string? parentPath, string? name)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
            throw new ArgumentException("Choose a parent directory.", nameof(parentPath));
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Enter a folder name.", nameof(name));

        string parent = ValidateSelection(parentPath);
        string folderName = name.Trim();
        if (folderName.Length == 0 || folderName is "." or ".." ||
            folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            folderName.Contains(Path.DirectorySeparatorChar) ||
            folderName.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Enter a valid folder name.", nameof(name));
        }

        string path = Path.GetFullPath(Path.Combine(parent, folderName));
        if (!IsAllowed(path))
            throw new UnauthorizedAccessException("The new directory must be inside an allowed server workspace root.");
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException($"A file or folder named '{folderName}' already exists.");

        DirectoryInfo directory = Directory.CreateDirectory(path);
        return new DirectoryEntry(directory.Name, directory.FullName, true);
    }

    private static bool IsHidden(DirectoryInfo directory) =>
        directory.Name.StartsWith('.') || directory.Attributes.HasFlag(FileAttributes.Hidden);
    private static string WithSeparator(string path) => Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
