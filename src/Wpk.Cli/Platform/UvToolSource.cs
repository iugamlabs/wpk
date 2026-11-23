using System.Text.RegularExpressions;
using Wpk.Core;

namespace Wpk.Cli.Platform;

public sealed partial class UvToolSource(IProcessRunner runner, Func<string?>? locate = null)
    : GlobalToolSource(runner, PackageManagerKind.Uv, SourceKind.Uv)
{
    public override async Task<SourceResult> CollectAsync(CancellationToken cancellationToken)
    {
        var executable = locate is null ? FindExecutable("uv") : locate();
        if (executable is null)
            return Unavailable("未在 PATH 中找到 uv。");
        executable = ResolvePath(executable, directory: false);

        var paths = await Task.WhenAll(
            RunAsync(new(executable, ["tool", "dir"]), cancellationToken),
            RunAsync(new(executable, ["tool", "dir", "--bin"]), cancellationToken)
        );
        var root = ResolvePath(ReadOutput(paths[0]).Trim());
        var bin = ResolvePath(ReadOutput(paths[1]).Trim());
        var result = await RunAsync(
            new(
                executable,
                ["tool", "list", "--show-paths", "--color", "never"],
                EnvironmentFor(root, bin)
            ),
            cancellationToken
        );
        var lines = Lines(ReadOutput(result));
        if (lines is ["No tools installed"])
            return Result([], result.StandardError);
        if (lines.Length == 0)
            return Result(
                [],
                result.StandardError.Trim() == "No tools installed" ? "" : result.StandardError
            );

        var records = new List<SoftwareRecord>();
        for (var index = 0; index < lines.Length; )
        {
            var tool = ToolLine().Match(lines[index++]);
            if (!tool.Success)
                return Result(records, "uv 工具清单包含无法识别的记录。");

            var id = tool.Groups["id"].Value;
            var directory = AbsolutePath(tool.Groups["path"].Value);
            if (!Identity.Same(Path.GetDirectoryName(directory), root))
                return Result(records, "uv 工具环境与当前工具目录不一致。");
            var aliases = new List<string>();
            while (index < lines.Length && lines[index].StartsWith("- ", StringComparison.Ordinal))
            {
                var command = lines[index++][2..];
                var separator = command.IndexOf(" (", StringComparison.Ordinal);
                aliases.Add(separator >= 0 ? command[..separator] : command);
            }
            var target = new UpgradeTarget(Manager, id, InstallScope.User, Root: root)
            {
                Executable = executable,
                BinDirectory = bin,
            };
            records.Add(
                Record(
                    target,
                    tool.Groups["version"].Value,
                    directory,
                    aliases,
                    "uv tool list 返回的持久工具环境。"
                )
            );
        }
        return Result(records, result.StandardError);
    }

    public override CommandSpec BuildCommand(UpgradeTarget target, bool nonInteractive)
    {
        ValidateEnvironment(target);
        AdapterValidation.Validate(target, Manager);
        if (!Path.IsPathFullyQualified(target.BinDirectory ?? ""))
            throw new InvalidOperationException("uv 工具的命令目录未知。");
        return new(
            target.Executable!,
            nonInteractive
                ? ["tool", "upgrade", "--no-progress", target.PackageId]
                : ["tool", "upgrade", target.PackageId],
            EnvironmentFor(target.Root!, target.BinDirectory!)
        );
    }

    private static Dictionary<string, string> EnvironmentFor(string root, string bin) =>
        new() { ["UV_TOOL_DIR"] = root, ["UV_TOOL_BIN_DIR"] = bin };

    [GeneratedRegex(
        @"\A(?<id>[a-z0-9][a-z0-9-]*) v(?<version>[^ ]+) \((?<path>.+)\)\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex ToolLine();
}
