using Wpk.Core;

namespace Wpk.Cli.Platform;

public abstract class GlobalToolSource(
    IProcessRunner runner,
    PackageManagerKind manager,
    SourceKind source
) : IInventorySource, IUpgradeAdapter
{
    public string Name => Manager.Key();
    public PackageManagerKind Manager => manager;

    public abstract Task<SourceResult> CollectAsync(CancellationToken cancellationToken);
    public abstract CommandSpec BuildCommand(UpgradeTarget target, bool nonInteractive);

    protected async Task<ProcessResult> RunAsync(CommandSpec command, CancellationToken token)
    {
        var result = await runner.RunAsync(command, TimeSpan.FromSeconds(10), false, token);
        token.ThrowIfCancellationRequested();
        if (result.TimedOut)
            throw new InvalidDataException($"{Name} 清单命令超时。");
        return result;
    }

    protected string ReadOutput(ProcessResult result)
    {
        if (result.ExitCode != 0)
            throw new InvalidDataException(
                $"{Name} 清单命令失败（{result.ExitCode}）。{result.StandardError.Trim()}"
            );
        return result.StandardOutput;
    }

    protected SourceResult Unavailable(string detail) =>
        new([], [new(Name, "managerUnavailable", detail, DiagnosticSeverity.Info)]);

    protected SourceResult Result(IReadOnlyList<SoftwareRecord> records, string issue)
    {
        if (
            string.IsNullOrWhiteSpace(issue)
            && records.Count != records.Select(r => r.Id).Distinct().Count()
        )
            issue = "全局工具清单包含重复的安装身份。";
        return string.IsNullOrWhiteSpace(issue)
            ? new(records, [])
            : new(records, [new(Name, "incompleteToolList", issue.Trim())], Partial: true);
    }

    protected SoftwareRecord Record(
        UpgradeTarget target,
        string version,
        string? directory,
        IReadOnlyList<string> aliases,
        string evidence,
        bool canUpgrade = true
    ) =>
        new()
        {
            Id = Identity.RecordId(Name, target.Root, target.PackageId),
            Source = source,
            NativeId = target.PackageId,
            Name = target.PackageId,
            Version = version,
            Scope = target.Scope,
            DirectoryPath = directory,
            CanonicalDirectory = directory,
            Aliases = aliases,
            Owner = Manager,
            UpgradeTarget = canUpgrade ? target : null,
            Evidence = [new("managedInstallation", target.Root!, evidence)],
        };

    protected void ValidateEnvironment(UpgradeTarget target)
    {
        if (
            target.Manager != Manager
            || target.Root is null
            || !Path.IsPathFullyQualified(target.Root)
            || !Path.IsPathFullyQualified(target.Executable ?? "")
        )
            throw new InvalidOperationException("全局工具的管理环境无效。");
    }

    protected static string? FindExecutable(string name) =>
        ExecutableLocator.Find(OperatingSystem.IsWindows() ? name + ".exe" : name);

    protected static string AbsolutePath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("管理器没有返回有效的绝对路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // Resolve ancestor links too. Version managers may switch a junction above node.exe or the prefix.
    protected static string ResolvePath(string path, bool directory = true)
    {
        path = AbsolutePath(path);
        var parent = Path.GetDirectoryName(path);
        if (parent is null)
            return path;
        var entry = Path.Combine(ResolvePath(parent), Path.GetFileName(path));
        FileSystemInfo info = directory ? new DirectoryInfo(entry) : new FileInfo(entry);
        return info.LinkTarget is not null
            ? AbsolutePath(info.ResolveLinkTarget(true)!.FullName)
            : entry;
    }

    protected static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
