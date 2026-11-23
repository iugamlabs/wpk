using System.Text.Json;
using System.Text.RegularExpressions;
using Wpk.Core;

namespace Wpk.Cli.Platform;

public sealed partial class NpmSource(IProcessRunner runner, Func<string?>? locate = null)
    : GlobalToolSource(runner, PackageManagerKind.Npm, SourceKind.Npm)
{
    public override async Task<SourceResult> CollectAsync(CancellationToken cancellationToken)
    {
        var launcher =
            locate is not null ? locate()
            : OperatingSystem.IsWindows() ? ExecutableLocator.Find("npm.exe", "npm.cmd")
            : ExecutableLocator.Find("npm");
        if (launcher is null)
            return Unavailable("未在 PATH 中找到 npm。");

        var executable = ResolvePath(launcher, directory: false);
        string[] entryPoint = [];
        if (OperatingSystem.IsWindows() && Identity.Same(Path.GetExtension(launcher), ".cmd"))
        {
            // Use Node directly to preserve argument boundaries. The standard npm.cmd layout
            // includes npm-cli.js and may select a newer copy under the configured prefix.
            var folder = Path.GetDirectoryName(executable)!;
            var bundledNode = Path.Combine(folder, "node.exe");
            var node = File.Exists(bundledNode) ? bundledNode : ExecutableLocator.Find("node.exe");
            var cli = Path.Combine(folder, "node_modules", "npm", "bin", "npm-cli.js");
            if (node is null || !File.Exists(cli))
                return Result([], "无法从 npm.cmd 定位 Node.js 和 npm-cli.js。");

            executable = ResolvePath(node, directory: false);
            var prefixScript = Path.Combine(Path.GetDirectoryName(cli)!, "npm-prefix.js");
            if (File.Exists(prefixScript))
            {
                var prefixResult = await RunAsync(
                    new(executable, [prefixScript]),
                    cancellationToken
                );
                var configuredPrefix = AbsolutePath(ReadOutput(prefixResult).Trim());
                var installedCli = Path.Combine(
                    configuredPrefix,
                    "node_modules",
                    "npm",
                    "bin",
                    "npm-cli.js"
                );
                if (File.Exists(installedCli))
                    cli = installedCli;
            }
            entryPoint = [ResolvePath(cli, directory: false)];
        }
        var prefix = await RunAsync(
            new(executable, [.. entryPoint, "prefix", "--global"]),
            cancellationToken
        );
        var root = ResolvePath(ReadOutput(prefix).Trim());
        var scope = ScopeFor(root);
        var modules = OperatingSystem.IsWindows()
            ? Path.Combine(root, "node_modules")
            : Path.Combine(root, "lib", "node_modules");
        var list = await RunAsync(
            new(
                executable,
                [.. entryPoint, "ls", "--global", "--depth=0", "--json", "--prefix", root]
            ),
            cancellationToken
        );
        if (list.ExitCode != 0 && string.IsNullOrWhiteSpace(list.StandardOutput))
            ReadOutput(list);

        using var json = JsonDocument.Parse(list.StandardOutput);
        var records = new List<SoftwareRecord>();
        var issue =
            list.ExitCode == 0 && !json.RootElement.TryGetProperty("error", out _)
                ? ""
                : $"npm 全局清单报告错误（{list.ExitCode}）。{list.StandardError.Trim()}";
        if (!json.RootElement.TryGetProperty("dependencies", out var packages))
            return Result(records, issue);

        foreach (var package in packages.EnumerateObject())
        {
            var id = package.Name;
            if (!PackageName().IsMatch(id))
            {
                issue = "npm 清单包含无法识别的包 ID。";
                continue;
            }
            if (
                !package.Value.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.String
            )
            {
                issue = "npm 清单包含缺少安装版本的包。";
                continue;
            }
            var directory = Path.Combine(modules, id.Replace('/', Path.DirectorySeparatorChar));
            var manifest = Path.Combine(directory, "package.json");
            string[] aliases = [];
            var canUpgrade = false;
            if (File.Exists(manifest))
            {
                try
                {
                    using var metadata = JsonDocument.Parse(File.ReadAllText(manifest));
                    var data = metadata.RootElement;
                    var name =
                        data.TryGetProperty("name", out var value)
                        && value.ValueKind == JsonValueKind.String
                            ? value.GetString()
                            : null;
                    aliases = ReadAliases(data, name);
                    canUpgrade =
                        Identity.Same(id, name) && new DirectoryInfo(directory).LinkTarget is null;
                }
                catch (Exception e)
                    when (e
                            is IOException
                                or UnauthorizedAccessException
                                or JsonException
                                or InvalidOperationException
                    )
                {
                    issue = "部分 npm 包的 package.json 无法读取。";
                }
            }
            else
                issue = "部分 npm 包缺少 package.json。";

            var target = new UpgradeTarget(Manager, id, scope, Root: root)
            {
                Executable = executable,
                EntryPoint = entryPoint.FirstOrDefault(),
            };
            records.Add(
                Record(
                    target,
                    version.GetString()!,
                    Directory.Exists(directory) ? directory : null,
                    aliases,
                    canUpgrade
                        ? "npm 全局 prefix 中的顶层包。"
                        : "npm 全局 prefix 中的顶层包，缺少可直接更新的包证据。",
                    canUpgrade
                )
            );
        }
        return Result(records, issue);
    }

    public override CommandSpec BuildCommand(UpgradeTarget target, bool nonInteractive)
    {
        ValidateEnvironment(target);
        if (
            !PackageName().IsMatch(target.PackageId)
            || (target.EntryPoint is not null && !Path.IsPathFullyQualified(target.EntryPoint))
        )
            throw new InvalidOperationException("npm 包身份或 npm-cli.js 路径无效。");
        var args = new List<string>();
        if (target.EntryPoint is not null)
            args.Add(target.EntryPoint);
        args.AddRange(["update", "--global", "--prefix", target.Root!]);
        if (nonInteractive)
            args.Add("--no-progress");
        args.AddRange(["--", target.PackageId]);
        return new(target.Executable!, args);
    }

    private static string[] ReadAliases(JsonElement data, string? name)
    {
        if (!data.TryGetProperty("bin", out var bin))
            return [];
        if (bin.ValueKind == JsonValueKind.Object)
            return bin.EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => p.Name)
                .ToArray();
        return bin.ValueKind == JsonValueKind.String && name is not null
            ? [name.Split('/')[^1]]
            : [];
    }

    private static InstallScope ScopeFor(string root)
    {
        if (IsUnder(Environment.SpecialFolder.UserProfile))
            return InstallScope.User;
        if (
            OperatingSystem.IsWindows()
            && (
                IsUnder(Environment.SpecialFolder.ProgramFiles)
                || IsUnder(Environment.SpecialFolder.ProgramFilesX86)
            )
        )
            return InstallScope.Machine;
        return InstallScope.Unknown;

        bool IsUnder(Environment.SpecialFolder folder)
        {
            var path = Environment.GetFolderPath(
                folder,
                Environment.SpecialFolderOption.DoNotVerify
            );
            return path.Length > 0
                && (
                    Identity.Same(root, path)
                    || root.StartsWith(
                        Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
        }
    }

    [GeneratedRegex(
        @"\A(?:@[a-z0-9_~-][a-z0-9._~-]*/)?[a-z0-9_~-][a-z0-9._~-]*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex PackageName();
}
