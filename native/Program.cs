using System.Diagnostics;
using System.Reflection;

namespace DesktopCanvas;

internal static class Program
{
    internal static string BuildVersion { get; } = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--self-test"])
            return SelfTest.Run();
        if (args is ["--wallpaper-benchmark"])
            return SelfTest.RunWallpaperBenchmark();
        if (args is ["--web-wallpaper-probe"])
            return SelfTest.RunWallpaperBenchmark(webWallpaperOnly: true);

        ApplicationConfiguration.Initialize();
        if (args is ["--input-test-window"])
        {
            Application.Run(CreateInputTestWindow());
            return 0;
        }

        Screen screen = Screen.PrimaryScreen!;
        bool thumbnailMode = args is ["--thumbnail-canvas"];
        const string HomeFrontArgument = "--home-front=";
        string homeFront = args.LastOrDefault(arg => arg.StartsWith(HomeFrontArgument, StringComparison.Ordinal))
            ?[HomeFrontArgument.Length..] ?? RealWindowCanvas.DefaultHomeFront;
        if (homeFront is not ("down" or "before" or "after" or "after-z"))
        {
            MessageBox.Show("--home-front=down / before / after / after-z のいずれかを指定してください。", "Desktop Canvas");
            return 1;
        }
        WallpaperMode? wallpaper = ParseWallpaper(args);
        if (wallpaper is null)
        {
            MessageBox.Show("--wallpaper=system / space-static / space-twinkle / space-drift / space-procedural / web-demo のいずれかを指定してください。",
                "Desktop Canvas");
            return 1;
        }
        if (wallpaper == WallpaperMode.WebDemo && args.Contains("--immersive"))
        {
            MessageBox.Show("Web壁紙デモは通常表示で試せます。--immersive を外して起動してください。", "Desktop Canvas");
            return 1;
        }
        using WindowPicker picker = new(screen.WorkingArea, thumbnailMode);
        if (picker.ShowDialog() != DialogResult.OK)
            return 0;

        if (!thumbnailMode)
        {
            ImmersiveLayout? immersive = args.Contains("--immersive") ? ImmersiveLayout.Find(screen) : null;
            if (args.Contains("--immersive") && immersive is null)
                MessageBox.Show("標準タスクバーの位置を取得できなかったため、通常表示で開始します。", "Desktop Canvas");
            RealWindowCanvas.Options options = new(RespectWindowLimits: args.Contains("--respect-window-limits"),
                KeepWindowSize: args.Contains("--keep-window-size"), HomeFront: homeFront, Wallpaper: wallpaper.Value);
            using RealWindowCanvas workspace = new(screen.WorkingArea, picker.SelectedWindows, options, immersive: immersive);
            if (workspace.WindowCount == 0)
            {
                MessageBox.Show("選んだ窓を配置できませんでした。窓を表示してから選び直してください。",
                    workspace.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 1;
            }
            Application.Run(workspace);
            return 0;
        }

        using CanvasWindow canvas = new(screen.WorkingArea);
        if (canvas.Start(picker.SelectedWindows, picker.DirectInput) is string error)
        {
            MessageBox.Show(error, "Desktop Canvas", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        Application.Run(canvas);
        return 0;
    }

    internal static WallpaperMode? ParseWallpaper(string[] args)
    {
        const string WallpaperArgument = "--wallpaper=";
        string? wallpaperArgument = args.LastOrDefault(arg => arg.StartsWith(WallpaperArgument, StringComparison.Ordinal))
            ?[WallpaperArgument.Length..];
        return wallpaperArgument switch
        {
            null => RealWindowCanvas.DefaultWallpaper,
            "system" => WallpaperMode.System,
            "space-static" => WallpaperMode.SpaceStatic,
            "space-twinkle" => WallpaperMode.SpaceTwinkle,
            "space-drift" => WallpaperMode.SpaceDrift,
            "space-procedural" => WallpaperMode.SpaceProcedural,
            "web-demo" => WallpaperMode.WebDemo,
            _ => null,
        };
    }

    private static Form CreateInputTestWindow()
    {
        Form form = new()
        {
            Text = "Desktop Canvas Input Test",
            Size = new Size(630, 450),
            StartPosition = FormStartPosition.CenterScreen,
        };
        TextBox editor = new()
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            Dock = DockStyle.Fill,
            Font = new Font("Yu Gothic UI", 13),
            Text = string.Join(Environment.NewLine, Enumerable.Range(1, 60)
                .Select(number => $"{number:00}    ここをクリックして文字を入力できます。")),
        };
        form.Controls.Add(editor);
        return form;
    }

    internal sealed class WindowPicker : Form
    {
        private readonly CheckedListBox windows = new() { Dock = DockStyle.Fill, CheckOnClick = true };
        private readonly CheckBox experimental = new()
        {
            Text = "DCA 内の入力を試す（Chrome・Edge・メモ帳）",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(3, 10, 3, 7),
        };
        private readonly Rectangle workArea;
        private readonly IReadOnlySet<nint>? excludedWindows;
        private readonly string browserPage = Path.Combine(AppContext.BaseDirectory, "scroll-test.html");
        private uint fixtureProcessId;

        internal WindowPicker(Rectangle workArea, bool thumbnailMode, IReadOnlySet<nint>? excludedWindows = null)
        {
            this.workArea = workArea;
            this.excludedWindows = excludedWindows;
            bool adding = excludedWindows is not null;
            Text = $"DCA {BuildVersion} — AoD を{(adding ? "追加" : "選択")}";
            StartPosition = adding ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(600, 408);
            MinimumSize = new Size(580, 405);

            FlowLayoutPanel buttons = new() { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
            buttons.Controls.AddRange([
                MakeButton("入力テスト窓を開く", OpenFixture),
                MakeButton("ブラウザ用ページを開く", OpenBrowser),
                MakeButton("一覧を更新", RefreshWindows),
            ]);
            FlowLayoutPanel bottom = new() { Dock = DockStyle.Fill, AutoSize = true };
            Button start = MakeButton(adding ? "選んだ窓を追加" : "選んだ窓で開始", AcceptSelection);
            bottom.Controls.Add(start);
            if (adding)
            {
                Button cancel = new() { Text = "キャンセル", AutoSize = true, DialogResult = DialogResult.Cancel };
                bottom.Controls.Add(cancel);
                CancelButton = cancel;
            }
            if (thumbnailMode)
                bottom.Controls.Add(experimental);
            AcceptButton = start;

            TableLayoutPanel layout = new()
            {
                Dock = DockStyle.Fill, Padding = new Padding(16),
                ColumnCount = 1, RowCount = 4,
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label
            {
                Text = adding
                    ? "追加する窓を選んでください。窓を開いた後は「一覧を更新」を押します。\n最小化・最大化中の窓は通常サイズに戻すと選べます。"
                    : thumbnailMode
                    ? "机に置くアプリの窓を選んでください。\n窓を開いた後は「一覧を更新」を押します。"
                    : "DCAに置く実ウィンドウを選んでください。開始後は余白のホイールで表示倍率を変更できます。\n窓を開いた後は「一覧を更新」を押します。",
                AutoSize = true,
                Margin = new Padding(3, 3, 3, 12),
            }, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            layout.Controls.Add(windows, 0, 2);
            layout.Controls.Add(bottom, 0, 3);
            Controls.Add(layout);
            RefreshWindows();
        }

        internal IReadOnlyList<Native.Candidate> SelectedWindows { get; private set; } = [];
        internal bool DirectInput => experimental.Checked;

        private static Button MakeButton(string text, Action action)
        {
            Button button = new() { Text = text, AutoSize = true };
            button.Click += (_, _) => action();
            return button;
        }

        private void RefreshWindows()
        {
            var previous = windows.CheckedItems.Cast<Native.Candidate>()
                .Select(candidate => (candidate.Handle, candidate.ProcessId)).ToHashSet();
            windows.BeginUpdate();
            try
            {
                windows.Items.Clear();
                foreach (Native.Candidate candidate in Native.ListWindows(workArea, fixtureProcessId))
                    if (excludedWindows is null ||
                        !excludedWindows.Contains(candidate.Handle) && !Native.IsZoomed(candidate.Handle))
                        windows.Items.Add(candidate, previous.Contains((candidate.Handle, candidate.ProcessId)));
            }
            finally
            {
                windows.EndUpdate();
            }
        }

        private void OpenFixture()
        {
            ProcessStartInfo start = new(Environment.ProcessPath!) { UseShellExecute = false };
            if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            start.ArgumentList.Add("--input-test-window");
            try
            {
                using Process? process = Process.Start(start);
                fixtureProcessId = (uint)(process?.Id ?? 0);
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                MessageBox.Show(this, exception.Message, Text);
            }
        }

        private void OpenBrowser()
        {
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo(browserPage) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                MessageBox.Show(this, exception.Message, Text);
            }
        }

        private void AcceptSelection()
        {
            SelectedWindows = windows.CheckedItems.Cast<Native.Candidate>().ToArray();
            if (SelectedWindows.Count == 0)
            {
                MessageBox.Show(this, "机に置く窓を1つ以上選んでください。", Text);
                return;
            }
            DialogResult = DialogResult.OK;
        }
    }
}
