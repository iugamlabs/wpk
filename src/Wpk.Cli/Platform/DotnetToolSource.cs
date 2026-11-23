using System.Text.Json;
using System.Text.RegularExpressions;
using Wpk.Core;

namespace Wpk.Cli.Platform;

public sealed partial class DotnetToolSource(IProcessRunner runner, Func<string?>? locate = null)
    : GlobalToolSource(runner, PackageManagerKind.Dotnet, SourceKind.Dotnet)
{
    public override async Task<SourceResult> CollectAsync(CancellationToken cancellationToken)
    {
        var executable = locate is null ? FindExecutable("dotnet") : locate();
        if (executable is null)
            return Unavailable("未在 PATH 中找到 .NET CLI。");
        executable = ResolvePath(executable, directory: false);
        var cliHome = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME");
        if (string.IsNullOrEmpty(cliHome))
            cliHome = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify
            );
        if (string.IsNullOrWhiteSpace(cliHome))
            return Result([], "无法确定 .NET CLI 的用户目录。");
        cliHome = ResolvePath(Path.GetFullPath(cliHome));
        var root = Path.Combine(cliHome, ".dotnet", "tools");
        var environment = EnvironmentFor(cliHome);

        var result = await RunAsync(
            new(executable, ["tool", "list", "--global", "--format", "json"], environment),
            cancellationToken
        );
        // Older SDKs reject --format. Keep compatibility with their table output.
        var table =
            result.ExitCode != 0
            && (
                result.StandardError.Contains("--format", StringComparison.Ordinal)
                || result.StandardOutput.Contains("--format", StringComparison.Ordinal)
            );
        if (table)
            result = await RunAsync(
                new(executable, ["tool", "list", "--global"], environment),
                cancellationToken
            );
        if (result.ExitCode != 0)
        {
            var sdks = await RunAsync(
                new(executable, ["--list-sdks"], environment),
                cancellationToken
            );
            if (sdks.ExitCode == 0 && string.IsNullOrWhiteSpace(sdks.StandardOutput))
                return Unavailable("未安装可管理全局工具的 .NET SDK。");
        }
        var output = ReadOutput(result);
        var entries = table ? ReadTable(output) : ReadJson(output);
        var records = new List<SoftwareRecord>();
        var issue = result.StandardError;
        foreach (var (id, version, commands) in entries)
        {
            if (!PackagePart().IsMatch(id) || !PackagePart().IsMatch(version))
            {
                issue = ".NET 工具清单包含无效的包 ID 或版本。";
                continue;
            }
            var directory = Path.Combine(
                root,
                ".store",
                id.ToLowerInvariant(),
                version.ToLowerInvariant()
            );
            var target = new UpgradeTarget(Manager, id, InstallScope.User, Root: root)
            {
                Executable = executable,
            };
            records.Add(
                Record(
                    target,
                    version,
                    Directory.Exists(directory) ? ResolvePath(directory) : null,
                    commands,
                    "dotnet tool list --global 返回的当前用户工具。"
                )
            );
        }
        return Result(records, issue);
    }

    public override CommandSpec BuildCommand(UpgradeTarget target, bool nonInteractive)
    {
        ValidateEnvironment(target);
        AdapterValidation.Validate(target, Manager);
        if (
            target.Scope != InstallScope.User
            || !PackagePart().IsMatch(target.PackageId)
            || !Identity.Same(Path.GetFileName(target.Root), "tools")
            || !Identity.Same(Path.GetFileName(Path.GetDirectoryName(target.Root)), ".dotnet")
        )
            throw new InvalidOperationException(".NET 全局工具的包身份或目录无效。");
        var home = Path.GetDirectoryName(Path.GetDirectoryName(target.Root))!;
        return new(
            target.Executable!,
            ["tool", "update", "--global", target.PackageId],
            EnvironmentFor(home)
        );
    }

    private static Dictionary<string, string> EnvironmentFor(string cliHome) =>
        new()
        {
            ["DOTNET_CLI_HOME"] = cliHome,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "1",
        };

    private static List<ToolEntry> ReadJson(string output)
    {
        using var json = JsonDocument.Parse(output);
        if (json.RootElement.GetProperty("version").GetInt32() != 1)
            throw new InvalidDataException("不支持此 .NET 工具清单版本。");
        return json
            .RootElement.GetProperty("data")
            .EnumerateArray()
            .Select(row => new ToolEntry(
                row.GetProperty("packageId").GetString() ?? "",
                row.GetProperty("version").GetString() ?? "",
                row.GetProperty("commands")
                    .EnumerateArray()
                    .Select(command => command.GetString())
                    .OfType<string>()
                    .ToArray()
            ))
            .ToList();
    }

    private static List<ToolEntry> ReadTable(string output)
    {
        var lines = Lines(output);
        if (lines.Length < 2 || !lines[1].All(c => c == '-'))
            throw new InvalidDataException("无法识别 .NET 工具清单表格。");
        return lines
            .Skip(2)
            .Select(line =>
            {
                var columns = WhiteSpace().Split(line, 3);
                if (columns.Length != 3)
                    throw new InvalidDataException(".NET 工具清单包含无法识别的记录。");
                return new ToolEntry(
                    columns[0],
                    columns[1],
                    columns[2]
                        .Split(
                            ',',
                            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
                        )
                );
            })
            .ToList();
    }

    private sealed record ToolEntry(string Id, string Version, string[] Commands);

    [GeneratedRegex(
        @"\A[a-z0-9][a-z0-9._+-]*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex PackagePart();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
