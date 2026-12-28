class Maieutics < Formula
  desc "Local-first AI agent runtime with Deno REPL, plugins, and browser UI"
  homepage "https://github.com/ghostflyby/Maieutics"
  license "Apache-2.0"
  head "https://github.com/ghostflyby/Maieutics.git", branch: "main"

  depends_on "dotnet" => :build
  depends_on "deno"

  def install
    ENV["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"

    os = OS.mac? ? "osx" : "linux"
    arch = Hardware::CPU.arm? ? "arm64" : "x64"
    rid = "#{os}-#{arch}"

    cd "deno" do
      system "deno", "install", "--frozen"
    end

    args = [
      "publish", "Maieutics/Maieutics.csproj",
      "-c", "Release",
      "-r", rid,
      "-p:PublishAot=true",
      "-p:BuildFrontend=true",
      "-p:AssetPackagingMode=External",
      "-o", buildpath/"publish"
    ]
    args << "-p:Version=#{version}" if version.to_s.match?(/^\d+\.\d+\.\d+/)

    system "dotnet", *args

    bin.install buildpath/"publish/maieutics"
    pkgshare.install Dir[buildpath/"publish/share/maieutics/*"]
  end

  test do
    assert_match "Usage:", shell_output("#{bin}/maieutics plugin --help")
    assert_path_exists pkgshare/"Browser/index.html.gz"
    assert_path_exists pkgshare/"Deno/maieutics-output-renderer/service.js.gz"
    assert_path_exists pkgshare/"Deno/maieutics-deno-repl/deno.json"
    assert_path_exists pkgshare/"Skills/index.tsv"

    config = testpath/"maieutics.json"
    config.write("{}\n")
    plugins_dir = testpath/"plugins"
    plugins_dir.mkpath
    discovery = testpath/"frontend.json"

    pid = spawn(
      {
        "DOTNET_USE_POLLING_FILE_WATCHER" => "1",
        "MAIEUTICS_PLUGINS_ROOT"          => plugins_dir.to_s,
        "MAIEUTICS_PLUGIN_APPROVALS"      => (testpath/"plugin-approvals.json").to_s,
      },
      (bin/"maieutics").to_s,
      "--config", config.to_s,
      "--web",
      "--ephemeral",
      "--frontend-discovery", discovery.to_s,
      in:  "/dev/null",
      out: (testpath/"stdout.log").to_s,
      err: (testpath/"stderr.log").to_s
    )
    begin
      deadline = Time.now + 30
      until (discovery.exist? && !discovery.empty?) || Process.waitpid(pid, Process::WNOHANG) || Time.now > deadline
        sleep 0.2
      end
      assert_path_exists discovery
      info = JSON.parse(discovery.read)
      url = info.fetch("url")
      token = info.fetch("token")

      ui_html = shell_output("curl --fail --silent #{url}/ui/")
      assert_match "<html", ui_html

      skills_json = shell_output("curl --fail --silent -H 'Authorization: Bearer #{token}' #{url}/v1/skills")
      assert_match "\"maieutics-rendering\"", skills_json
    ensure
      begin
        Process.kill("TERM", pid)
        Process.wait(pid)
      rescue Errno::ESRCH, Errno::ECHILD
        nil
      end
    end
  end
end
