namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>直接启动测试 apphost 时只模拟 uv/Git/启动输出；测试发现仍由 vstest 承担。绝不安装包、克隆仓库或出网。</summary>
internal static class TestCommand
{
    public static string ExecutablePath => Path.ChangeExtension(typeof(TestCommand).Assembly.Location, ".exe");
    public const string GitHash = "7fd1a60b01f997db035e0ba4f1b74777e2f72f9c";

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
            Thread.Sleep(TimeSpan.FromSeconds(30)); // 留在运行态，供就绪探测与停止回归使用。
            return 0;
        }
        if (args is ["venv", ..]) return 0;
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
        if (command == "freeze") Console.WriteLine("torch==1.0");
        if (command == "list")
        {
            Console.Error.WriteLine("warning: simulated pip diagnostic");
            Console.WriteLine(args.Contains("test-large-output")
                ? new string('x', 1_100_000)
                : "Package  Version\n-------  -------\ntorch    1.0");
        }
        return command is "freeze" or "list" or "install" or "uninstall" ? 0 : 2;
    }
}
