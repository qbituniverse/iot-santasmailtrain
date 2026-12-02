using System.Security.Cryptography;
using System.Text;

namespace NorthPole.Hq.Wishes;

/// <summary>
/// The short tag each of the family goes by in the logs, such as <c>child-3f9a</c>, so no log line names a child: HQ's,
/// the signal box's and the ears' logs keep only these. A tag comes from the child's profile id, keyed with a secret HQ
/// makes once and keeps in its data folder, so it's the same on every run, and the log is no help to anyone guessing
/// ids. The elves' dashboard shows each tag beside its name, in The Pi's drawer.
/// </summary>
public sealed class ChildTags
{
    readonly byte[] _key;

    public ChildTags(string dataDirectory)
    {
        var dir = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "log-tags.key");
        if (File.Exists(file) && File.ReadAllBytes(file) is { Length: >= 32 } key)
        {
            _key = key;
            return;
        }
        _key = RandomNumberGenerator.GetBytes(32);
        var create = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(file, create);
        stream.Write(_key);
    }

    /// <summary>The tag for the profile <paramref name="childId"/>: "child-" and four hex digits.</summary>
    public string Of(string childId) =>
        "child-" + Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(childId)))[..4];

    /// <summary>Gives each of the family its tag, as the settings are read.</summary>
    public void Tag(IEnumerable<ChildOptions> family)
    {
        foreach (var child in family) child.Tag = Of(child.Id);
    }
}
