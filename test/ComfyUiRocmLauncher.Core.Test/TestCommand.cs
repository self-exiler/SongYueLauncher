namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>直接启动测试 apphost 时只模拟 uv/Git/启动输出；测试发现仍由 vstest 承担。绝不安装包、克隆仓库或出网。</summary>
internal static class TestCommand
{
    public static string ExecutablePath => Path.ChangeExtension(typeof(TestCommand).Assembly.Location, ".exe");
    public const string GitHash = "7fd1a60b01f997db035e0ba4f1b74777e2f72f9c";

    public static string MakeVenv(string path)
    {
        var scripts = Directory.CreateDirectory(Path.Combine(path, "Scripts")).FullName;
        var python = Path.Combine(scripts, "python.exe");
        File.WriteAllText(Path.Combine(path, "pyvenv.cfg"), "test fixture");
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(ExecutablePath)!))
            File.Copy(file, Path.Combine(scripts, Path.GetFileName(file)), overwrite: true);
        File.Copy(ExecutablePath, python, overwrite: true);
        return python;
    }

    public static int Main(string[] args)
    {
        if (args is ["main.py", ..])
        {
            Console.WriteLine("test-launch:" + System.Text.Json.JsonSerializer.Serialize(new
            {
                WorkingDirectory = Directory.GetCurrentDirectory(),
                Arguments = args[1..],
                CustomEnv = Environment.GetEnvironmentVariable("CRL_TEST_LAUNCH_ENV"),
                GithubEndpoint = Environment.GetEnvironmentVariable("GITHUB_ENDPOINT"),
                TritonCacheDir = Environment.GetEnvironmentVariable("TRITON_CACHE_DIR"),
                TunableCacheDir = Environment.GetEnvironmentVariable("PYTORCH_TUNABLEOP_CACHE_DIR"),
            }));
            if (Environment.GetEnvironmentVariable("CRL_TEST_READY_SIGNAL") == "1")
                Console.WriteLine("To see the GUI go to: http://127.0.0.1:8188");
            Thread.Sleep(TimeSpan.FromSeconds(30)); // 留在运行态，供就绪探测与停止回归使用。
            return 0;
        }
        if (args is ["venv", ..])
        {
            if (args.Contains("--no-project")) MakeVenv(args[^1]);
            return 0;
        }
        if (args is ["-I", "-B", "-u", "-X", "utf8", "-c", _, .. var targets])
        {
            Console.WriteLine("test-probe:" + string.Join(' ', targets));
            return File.Exists("fail-runtime") ? 1 : 0;
        }
        // 只模拟插件更新的命令，不启动 Git、uv 或连接远端。
        if (args is ["-c", "http.lowSpeedLimit=1000", "-c", "http.lowSpeedTime=15", .. var remaining])
            args = remaining;
        if (args is ["fetch", "--prune", "--", _, _] && File.Exists("plugin-fixture"))
            return Environment.GetEnvironmentVariable("GIT_DIR") == Path.GetFullPath(".git") ? 0 : 3;
        if (args is ["merge", "--ff-only", "refs/remotes/__launcher/fetch"] && File.Exists("plugin-fixture"))
        {
            File.WriteAllText(Path.Combine(".git", "refs", "heads", "main"), GitHash);
            File.WriteAllText("requirements.txt", "fixture==1");
            return 0;
        }
        if (args is ["ls-remote", "--", _, var reference])
        {
            if (Environment.GetEnvironmentVariable("GIT_TERMINAL_PROMPT") != "0" ||
                Environment.GetEnvironmentVariable("GCM_INTERACTIVE") != "never") return 3;
            Console.WriteLine("warning: simulated git diagnostic");
            Console.WriteLine($"{GitHash}\t{reference}");
            return 0;
        }
        if (args is ["rev-parse", "HEAD"])
        {
            Console.Error.WriteLine("warning: simulated git diagnostic");
            Console.WriteLine(GitHash);
            return 0;
        }
        if (args is not ["pip", var command, ..]) return 2;
        if (command == "install" && args.Contains("--"))
        {
            Console.WriteLine("test-wheel:" + System.Text.Json.JsonSerializer.Serialize(args));
            return args[^1] == "test-wheel-fails" ? 1 : 0;
        }
        if (command == "freeze")
            Console.WriteLine("torch==1.0\nrocm==10.4.0a20261205\nrocm-sdk-devel==10.4.0a20261209\n" +
                "amd-torchaudio-device-gfx1031==1.0\nnumpy==2.0\ncomfy-kitchen @ https://example.invalid/fork.whl");
        if (command == "list")
        {
            Console.Error.WriteLine("warning: simulated pip diagnostic");
            Console.WriteLine(args.Contains("--format")
                ? args.Any(a => a.Contains(".songyue-envs")) ? "numpy==2.0\ncomfy-kitchen==0.2.43" :
                    "numpy==2.0\ntorch==1.0\nrocm==10.4.0a20261205\nrocm-sdk-devel==10.4.0a20261205\ncomfy-kitchen==0.2.43"
                : args.Contains("test-large-output")
                ? new string('x', 1_100_000)
                : "Package  Version\n-------  -------\ntorch    1.0");
        }
        if (command == "install")
        {
            Console.WriteLine("test-install:" + System.Text.Json.JsonSerializer.Serialize(args));
            if (Array.IndexOf(args, "-r") is >= 0 and var requirements)
                Console.WriteLine("test-requirements:" + System.Text.Json.JsonSerializer.Serialize(File.ReadAllLines(args[requirements + 1])));
            if (Array.IndexOf(args, "--constraint") is >= 0 and var constraints)
                Console.WriteLine("test-constraints:" + System.Text.Json.JsonSerializer.Serialize(File.ReadAllLines(args[constraints + 1])));
            return args.Any(a => a.StartsWith("torch[device-")) && File.Exists("fail-install") ? 1 : 0;
        }
        if (command == "check") return File.Exists("fail-check") ? 1 : 0;
        return command is "freeze" or "list" or "install" or "uninstall" ? 0 : 2;
    }
}
