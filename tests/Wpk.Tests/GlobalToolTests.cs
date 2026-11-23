using Wpk.Cli;
using Wpk.Cli.Platform;
using Wpk.Core;

namespace Wpk.Tests;

public sealed class GlobalToolTests
{
    [Fact]
    public async Task NpmPinsThePrefixAndUsesTheScopedPackageIdInsteadOfTheCommandAlias()
    {
        using var temp = new TempDirectory();
        var root = temp.Create("npm prefix");
        var directory = temp.Create("npm prefix/node_modules/@example/tool");
        File.WriteAllText(
            Path.Combine(directory, "package.json"),
            """{"name":"@example/tool","bin":{"example-command":"cli.js"}}"""
        );
        var executable = Path.Combine(temp.Root, "npm.exe");
        var runner = new StubRunner(command =>
            command.Arguments[0] switch
            {
                "prefix" => new(0, root, ""),
                "ls" => new(0, """{"dependencies":{"@example/tool":{"version":"2.0.0"}}}""", ""),
                _ => throw new InvalidOperationException(),
            }
        );
        var source = new NpmSource(runner, () => executable);
        var snapshot = await new InventoryService([source]).CollectAsync(default);
        var match = Assert.Single(
            SearchService.Find(snapshot.Instances, "example-command", exact: true)
        );
        Assert.Equal(Path.GetFullPath(directory), Assert.Single(match.Instance.Directories));
        var target = UpgradePlanner.Decide(match.Instance, null, snapshot.Instances).Target!;
        Assert.Equal(root, target.Root);
        var command = source.BuildCommand(target, nonInteractive: true);
        Assert.Equal(executable, command.FileName);
        Assert.Equal(
            ["update", "--global", "--prefix", root, "--no-progress", "--", "@example/tool"],
            command.Arguments
        );
    }

    [Fact]
    public async Task UvKeepsToolAndCommandDirectoriesSeparateWhenPlanningAnUpgrade()
    {
        using var temp = new TempDirectory();
        var root = temp.Create("uv environments (custom)");
        var bin = temp.Create("command bin");
        var directory = Path.Combine(root, "example-tool");
        var executable = Path.Combine(temp.Root, "uv.exe");
        var runner = new StubRunner(command =>
        {
            if (command.Arguments[1] == "dir")
                return new(0, command.Arguments.Contains("--bin") ? bin : root, "");
            Assert.Equal(bin, command.Environment!["UV_TOOL_BIN_DIR"]);
            Assert.Equal(root, command.Environment["UV_TOOL_DIR"]);
            return new(
                0,
                $"example-tool v1.0 ({directory})\n- example ({Path.Combine(bin, "example.exe")})\n",
                ""
            );
        });
        var source = new UvToolSource(runner, () => executable);
        var record = Assert.Single((await source.CollectAsync(default)).Records);
        Assert.Equal(directory, record.DirectoryPath);
        Assert.Equal("example", Assert.Single(record.Aliases));
        var upgrade = source.BuildCommand(record.UpgradeTarget!, nonInteractive: true);
        Assert.Equal(bin, upgrade.Environment!["UV_TOOL_BIN_DIR"]);
        Assert.Equal(root, upgrade.Environment["UV_TOOL_DIR"]);
        Assert.Equal(["tool", "upgrade", "--no-progress", "example-tool"], upgrade.Arguments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DotnetReadsJsonOrAnOlderSdkTableAndPinsTheGlobalProfile(bool supportsJson)
    {
        using var temp = new TempDirectory();
        using var environment = new EnvVarScope(("DOTNET_CLI_HOME", temp.Root));
        var executable = Path.Combine(temp.Root, "dotnet.exe");
        var runner = new StubRunner(command =>
            command.Arguments.Contains("--format")
                ? supportsJson
                    ? new(
                        0,
                        """{"version":1,"data":[{"packageId":"example.tool","version":"1.0.0","commands":["example"]}]}""",
                        ""
                    )
                    : new(1, "", "Unrecognized command or argument '--format'.")
                : new(
                    0,
                    "包 ID        版本         命令\n-------------------------------------\nexample.tool   1.0.0        example\n",
                    ""
                )
        );
        var source = new DotnetToolSource(runner, () => executable);
        var record = Assert.Single((await source.CollectAsync(default)).Records);
        Assert.Equal("example", Assert.Single(record.Aliases));
        Assert.Equal(Path.Combine(temp.Root, ".dotnet", "tools"), record.UpgradeTarget!.Root);
        var upgrade = source.BuildCommand(record.UpgradeTarget, nonInteractive: true);
        Assert.Equal(temp.Root, upgrade.Environment!["DOTNET_CLI_HOME"]);
        Assert.Equal(["tool", "update", "--global", "example.tool"], upgrade.Arguments);
    }

    [Theory]
    [InlineData("uv", ExitCodes.Undetermined)]
    [InlineData("registry", ExitCodes.Success)]
    public async Task OnlyAnIncompleteRelevantSourceBlocksAToolUpgrade(
        string failingSource,
        int expected
    )
    {
        var source = new UvToolSource(new FakeRunner());
        var target = new UpgradeTarget(
            PackageManagerKind.Uv,
            "example",
            InstallScope.User,
            Root: @"C:\tools"
        )
        {
            Executable = @"C:\uv.exe",
            BinDirectory = @"C:\bin",
        };
        var record = Fixtures.Record("uv:one", SourceKind.Uv) with
        {
            NativeId = target.PackageId,
            Owner = target.Manager,
            UpgradeTarget = target,
        };
        var snapshot = new InventorySnapshot(
            [Fixtures.Instance(record)],
            [new(failingSource, "sourceFailed", "snapshot incomplete")],
            Partial: true
        );
        var runner = new FakeRunner();
        var app = new CliApplication(
            new FakeInventory(snapshot),
            [source],
            runner,
            new FakeOpener(),
            new StringWriter(),
            new StringWriter(),
            _ => true
        );
        Assert.Equal(expected, await app.RunAsync(["up", "example", "--via", "uv", "--json"]));
        Assert.Equal(expected == ExitCodes.Success ? 1 : 0, runner.Calls);
    }

    [Fact]
    public void IdenticalPackageIdsInDifferentToolEnvironmentsStaySeparate()
    {
        var manager = PackageManagerKind.Npm;
        var first = Fixtures.Record("npm:one", SourceKind.Npm) with
        {
            Owner = manager,
            UpgradeTarget = new(manager, "app", InstallScope.User, Root: @"C:\first")
            {
                Executable = @"C:\first\npm.exe",
            },
        };
        var second = first with
        {
            Id = "npm:two",
            UpgradeTarget = first.UpgradeTarget with { Root = @"C:\second" },
        };
        var inventory = new InstanceMerger().Merge([first, second]);
        Assert.Equal(2, inventory.Count);
        Assert.All(inventory, instance =>
            Assert.True(UpgradePlanner.Decide(instance, manager, inventory).Allowed)
        );
    }

    private sealed class StubRunner(Func<CommandSpec, ProcessResult> run) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            CommandSpec command,
            TimeSpan? timeout,
            bool streamOutput,
            CancellationToken cancellationToken
        ) => Task.FromResult(run(command));
    }
}
