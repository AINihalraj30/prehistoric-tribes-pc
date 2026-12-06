// BYOG Launcher for Prehistoric Tribes PC Remaster.
// Verifies the user's original PrehistoricTribes-240.jar by SHA-256,
// transpiles & patches it into C#, compiles PrehistoricTribesPC.exe using
// the built-in .NET Framework 4.0 C# compiler, and launches the game.
// Original code for the Prehistoric Tribes PC project (MIT).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using PtPort.Transpiler;

namespace PtPort.Launcher {

static class Program {
    public const string ExpectedJarSha256 = "5BB2FDA7636C612D2E985DCA21ABEA834893ED1340097A60DEF187F364512165";
    public const string JarFileName = "PrehistoricTribes-240.jar";
    public const string GameExeName = "PrehistoricTribesPC.exe";

    [STAThread]
    static int Main(string[] args) {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        bool cli = false;
        bool rebuild = false;
        string cliJar = null;
        for (int i = 0; i < args.Length; i++) {
            if (args[i] == "--cli") cli = true;
            else if (args[i] == "--rebuild") rebuild = true;
            else if (cliJar == null && !args[i].StartsWith("-", StringComparison.Ordinal)) cliJar = args[i];
        }

        if (cli) {
            return RunCli(baseDir, cliJar);
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string exePath = Path.Combine(baseDir, GameExeName);
        string localJar = Path.Combine(baseDir, JarFileName);

        if (!rebuild && File.Exists(exePath) && File.Exists(localJar) &&
            string.Equals(ComputeSha256(localJar), ExpectedJarSha256, StringComparison.OrdinalIgnoreCase)) {
            LaunchGame(exePath, baseDir);
            return 0;
        }

        string selectedJar = null;
        if (File.Exists(localJar) &&
            string.Equals(ComputeSha256(localJar), ExpectedJarSha256, StringComparison.OrdinalIgnoreCase)) {
            selectedJar = localJar;
        } else {
            using (var dlg = new OpenFileDialog()) {
                dlg.Title = "Select your original PrehistoricTribes-240.jar";
                dlg.Filter = "J2ME JAR (*.jar)|*.jar|All files (*.*)|*.*";
                dlg.InitialDirectory = baseDir;
                if (dlg.ShowDialog() != DialogResult.OK) return 1;
                selectedJar = dlg.FileName;
            }
        }

        string actualHash = ComputeSha256(selectedJar);
        if (!string.Equals(actualHash, ExpectedJarSha256, StringComparison.OrdinalIgnoreCase)) {
            MessageBox.Show(
                "The selected JAR does not match the supported Prehistoric Tribes (240x320) release.\n\n" +
                "Expected SHA-256:\n" + ExpectedJarSha256 + "\n\n" +
                "Selected file SHA-256:\n" + actualHash,
                "Prehistoric Tribes BYOG - Invalid JAR",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 2;
        }

        using (var form = new SetupForm(baseDir, selectedJar)) {
            Application.Run(form);
            if (!form.Succeeded) return 3;
        }

        LaunchGame(exePath, baseDir);
        return 0;
    }

    static int RunCli(string baseDir, string jarPath) {
        string targetJar = jarPath ?? Path.Combine(baseDir, JarFileName);
        if (!File.Exists(targetJar)) {
            Console.Error.WriteLine("JAR not found: " + targetJar);
            return 1;
        }
        string hash = ComputeSha256(targetJar);
        if (!string.Equals(hash, ExpectedJarSha256, StringComparison.OrdinalIgnoreCase)) {
            Console.Error.WriteLine("SHA-256 mismatch. Expected " + ExpectedJarSha256 + ", got " + hash);
            return 2;
        }
        BuildGame(baseDir, targetJar, Console.WriteLine);
        return 0;
    }

    public static void BuildGame(string baseDir, string sourceJarPath, Action<string> log) {
        string gameSrcDir = Path.Combine(baseDir, "src", "Game");
        if (!Directory.Exists(gameSrcDir)) {
            throw new DirectoryNotFoundException("Missing source folder: " + gameSrcDir);
        }

        string localJar = Path.Combine(baseDir, JarFileName);
        if (!string.Equals(Path.GetFullPath(sourceJarPath), Path.GetFullPath(localJar), StringComparison.OrdinalIgnoreCase)) {
            log("Copying " + JarFileName + "...");
            File.Copy(sourceJarPath, localJar, true);
        }

        string buildDir = Path.Combine(baseDir, "build");
        Directory.CreateDirectory(buildDir);
        string transpiledPath = Path.Combine(buildDir, "TranspiledGame.cs");

        log("Transpiling JVM bytecode to C#...");
        string code = JarTranspiler.Transpile(localJar);

        log("Applying PC Remaster hooks...");
        code = GamePatcher.Apply(code);
        File.WriteAllText(transpiledPath, code, new UTF8Encoding(false));

        string cscPath = FindCsc();
        log("Compiling " + GameExeName + " with .NET Framework...");

        var csFiles = new List<string>();
        csFiles.Add(transpiledPath);
        foreach (string f in Directory.GetFiles(gameSrcDir, "*.cs")) {
            csFiles.Add(f);
        }
        csFiles.Sort(StringComparer.OrdinalIgnoreCase);

        string exePath = Path.Combine(baseDir, GameExeName);
        string iconPath = Path.Combine(gameSrcDir, "icon.ico");
        string rspPath = Path.Combine(buildDir, "compile.rsp");

        var rsp = new StringBuilder();
        rsp.AppendLine("/nologo");
        rsp.AppendLine("/target:winexe");
        rsp.AppendLine("/optimize+");
        rsp.AppendLine("/out:\"" + exePath + "\"");
        if (File.Exists(iconPath)) {
            rsp.AppendLine("/win32icon:\"" + iconPath + "\"");
            string localIcon = Path.Combine(baseDir, "icon.ico");
            if (!File.Exists(localIcon)) File.Copy(iconPath, localIcon, true);
        }
        rsp.AppendLine("/r:System.Drawing.dll");
        rsp.AppendLine("/r:System.Windows.Forms.dll");
        rsp.AppendLine("/r:System.IO.Compression.dll");
        rsp.AppendLine("/r:System.IO.Compression.FileSystem.dll");
        foreach (string f in csFiles) {
            rsp.AppendLine("\"" + f + "\"");
        }
        File.WriteAllText(rspPath, rsp.ToString(), new UTF8Encoding(false));

        var psi = new ProcessStartInfo {
            FileName = cscPath,
            Arguments = "@\"" + rspPath + "\"",
            WorkingDirectory = baseDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using (var proc = Process.Start(psi)) {
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0) {
                throw new InvalidOperationException("Compilation failed (exit " + proc.ExitCode + "):\n" + stdout + "\n" + stderr);
            }
        }
        log("Build complete!");
    }

    static string FindCsc() {
        string[] candidates = new[] {
            @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
            @"C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe",
            Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe"),
        };
        foreach (string c in candidates) {
            if (File.Exists(c)) return c;
        }
        throw new FileNotFoundException("Could not find .NET Framework 4.0 csc.exe.");
    }

    static void LaunchGame(string exePath, string workDir) {
        var psi = new ProcessStartInfo {
            FileName = exePath,
            WorkingDirectory = workDir,
            UseShellExecute = true,
        };
        Process.Start(psi);
    }

    public static string ComputeSha256(string path) {
        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(path)) {
            byte[] hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }
    }
}

sealed class SetupForm : Form {
    readonly string _baseDir;
    readonly string _jarPath;
    readonly Label _status;
    readonly ProgressBar _bar;
    public bool Succeeded { get; private set; }

    public SetupForm(string baseDir, string jarPath) {
        _baseDir = baseDir;
        _jarPath = jarPath;
        Text = "Prehistoric Tribes PC — BYOG Setup";
        ClientSize = new Size(460, 120);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        _status = new Label {
            Left = 18, Top = 18, Width = 424, Height = 36,
            Text = "Preparing Prehistoric Tribes PC...",
            Font = new Font("Segoe UI", 9.5f),
        };
        _bar = new ProgressBar {
            Left = 18, Top = 64, Width = 424, Height = 22,
            Style = ProgressBarStyle.Marquee,
        };
        Controls.Add(_status);
        Controls.Add(_bar);

        Shown += (s, e) => {
            var t = new Thread(RunBuild) { IsBackground = true };
            t.Start();
        };
    }

    void RunBuild() {
        try {
            Program.BuildGame(_baseDir, _jarPath, msg => {
                if (!IsDisposed) {
                    BeginInvoke((Action)(() => _status.Text = msg));
                }
            });
            Succeeded = true;
            if (!IsDisposed) BeginInvoke((Action)Close);
        } catch (Exception ex) {
            if (!IsDisposed) {
                BeginInvoke((Action)(() => {
                    MessageBox.Show(this, ex.Message, "Prehistoric Tribes BYOG — Build Error",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Close();
                }));
            }
        }
    }
}
}
