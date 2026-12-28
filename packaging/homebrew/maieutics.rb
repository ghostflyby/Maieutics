class Maieutics < Formula
  desc "Local-first AI agent runtime with Deno REPL, plugins, and browser UI"
  homepage "https://github.com/ghostflyby/Maieutics"
  license "Apache-2.0"
  head "https://github.com/ghostflyby/Maieutics.git", branch: "main"

  depends_on "dotnet" => :build
  depends_on "deno"
  uses_from_macos "sqlite"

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
      "-p:SqliteProviderMode=System",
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

    require "net/http"
    require "uri"

    config = testpath/"maieutics.json"
    config.write("{}\n")
    plugins_dir = testpath/"plugins"
    plugins_dir.mkpath
    discovery = testpath/"frontend.json"

    stdout_r, stdout_w = IO.pipe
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
      out: stdout_w,
      err: (testpath/"stderr.log").to_s
    )
    stdout_w.close
    begin
      deadline = Process.clock_gettime(Process::CLOCK_MONOTONIC) + 30
      ready = false
      until ready
        remaining = deadline - Process.clock_gettime(Process::CLOCK_MONOTONIC)
        break if remaining <= 0
        break unless stdout_r.wait_readable(remaining)

        line = stdout_r.gets
        break if line.nil?

        ready = line.start_with?("Browser discovery (private): ")
      end
      assert ready, "Maieutics did not emit browser discovery readiness signal"
      assert_path_exists discovery
      info = JSON.parse(discovery.read)
      base_uri = URI.parse(info.fetch("url"))
      token = info.fetch("token")

      Net::HTTP.start(base_uri.host, base_uri.port) do |http|
        ui_response = http.get("/ui/")
        assert_equal "200", ui_response.code
        assert_match "<html", ui_response.body

        skills_request = Net::HTTP::Get.new("/v1/skills")
        skills_request["Authorization"] = "Bearer #{token}"
        skills_response = http.request(skills_request)
        assert_equal "200", skills_response.code
        assert_match "\"maieutics-rendering\"", skills_response.body
      end
    ensure
      stdout_r.close unless stdout_r.closed?
      begin
        Process.kill("TERM", pid)
        Process.wait(pid)
      rescue Errno::ESRCH, Errno::ECHILD
        nil
      end
    end
  end
end
