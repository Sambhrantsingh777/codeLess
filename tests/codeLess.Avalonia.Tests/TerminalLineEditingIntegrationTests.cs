using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Real shells (zsh / bash) on a real PTY, driven like a user types: the screen must show exactly the command line
    /// the shell holds after mid-line inserts, wrapping at the right margin, backspacing across the wrap, a resize while
    /// a long line is being typed and history edits ("the terminal sometimes overwrites typed text").
    /// </summary>
    public class TerminalLineEditingIntegrationTests
    {
        private static bool IsUnix => !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        /// <summary>Screen rows from the prompt marker to the cursor row, concatenated without padding (soft wraps joined).</summary>
        private static string CommandLineFromScreen(Vt100TerminalBuffer b, string promptMarker)
        {
            var rows = new string[b.Rows];
            for (int r = 0; r < b.Rows; r++)
            {
                var sb = new StringBuilder(b.Cols);
                for (int c = 0; c < b.Cols; c++)
                {
                    char ch = b.GetCell(r, c).Char;
                    sb.Append(ch == '\0' ? ' ' : ch);
                }
                rows[r] = sb.ToString();
            }
            int start = -1;
            for (int r = b.CursorRow; r >= 0; r--)
                if (rows[r].Contains(promptMarker)) { start = r; break; }
            if (start < 0) return "<no prompt on screen>\n" + string.Join("\n", rows);
            var line = new StringBuilder();
            for (int r = start; r < b.Rows; r++)
            {
                bool lastRow = r == b.Rows - 1 || rows[r + 1].Trim().Length == 0 || r >= b.CursorRow;
                line.Append(lastRow ? rows[r].TrimEnd() : rows[r]);
                if (lastRow) break;
            }
            string s = line.ToString();
            int p = s.IndexOf(promptMarker, StringComparison.Ordinal);
            return s.Substring(p + promptMarker.Length);
        }

        private static string WaitLine(ConPtyTerminalSession s, string marker, string expected, int ms = 4000)
        {
            string got = "";
            var end = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < end)
            {
                got = CommandLineFromScreen(s.Buffer, marker);
                if (got == expected) return got;
                Thread.Sleep(50);
            }
            return got;
        }

        private static void Type(ConPtyTerminalSession s, string text, int perCharMs = 0)
        {
            foreach (char ch in text)
            {
                s.WriteInput(ch.ToString());
                if (perCharMs > 0) Thread.Sleep(perCharMs);
            }
        }

        private static void RunScenarios(string shell, string[] args)
        {
            if (!IsUnix || !File.Exists(shell)) return;
            string ws = Path.Combine(Path.GetTempPath(), "codeLess_lineedit_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(ws);
            const string M = "PRMT> ";
            string cmd = shell + " " + string.Join(" ", args);
            var s = new ConPtyTerminalSession(null, cmd, ws, 40, 16);
            try
            {
                // deterministic prompt
                s.WriteInput(shell.EndsWith("zsh") ? "PROMPT='PRMT> '\r" : "PS1='PRMT> '\r");
                Thread.Sleep(600);
                s.WriteInput("clear\r");
                Thread.Sleep(400);

                // 1) insert in the middle of the line
                Type(s, "echo hello world", 3);
                s.WriteInput("\x1b[D\x1b[D\x1b[D\x1b[D\x1b[D\x1b[D");
                Type(s, "XYZ", 3);
                Assert.Equal("echo helloXYZ world", WaitLine(s, M, "echo helloXYZ world"));
                s.WriteInput("\x05\x15"); // end of line, kill line (bash ^U kills only left of the cursor)
                Thread.Sleep(200);

                // 2) wrap past the right margin (40 cols), typed char by char
                string longArg = new string('a', 30) + new string('b', 30) + new string('c', 15);
                Type(s, "echo " + longArg, 2);
                Assert.Equal("echo " + longArg, WaitLine(s, M, "echo " + longArg));

                // 3) backspace back across the wrap
                for (int i = 0; i < 40; i++) s.WriteInput("\x7f");
                string afterBs = ("echo " + longArg).Substring(0, ("echo " + longArg).Length - 40);
                Assert.Equal(afterBs, WaitLine(s, M, afterBs));
                Type(s, "ZZZ", 2);
                Assert.Equal(afterBs + "ZZZ", WaitLine(s, M, afterBs + "ZZZ"));
                s.WriteInput("\x05\x15");
                Thread.Sleep(200);

                // 4) resize while a long line is being typed, then keep typing
                Type(s, "echo " + new string('q', 50), 1);
                Thread.Sleep(200);
                s.Resize(60, 16);
                Thread.Sleep(400);
                Type(s, "TAIL", 2);
                string exp4 = "echo " + new string('q', 50) + "TAIL";
                Assert.Equal(exp4, WaitLine(s, M, exp4));
                s.WriteInput("\x05\x15");
                Thread.Sleep(200);
                s.Resize(40, 16);
                Thread.Sleep(400);

                // 4b) narrow the terminal while a long line is being typed (reflow), then keep typing
                s.Resize(60, 16);
                Thread.Sleep(400);
                Type(s, "echo " + new string('r', 45), 1);
                Thread.Sleep(200);
                s.Resize(40, 16);
                Thread.Sleep(400);
                Type(s, "END", 2);
                string exp4b = "echo " + new string('r', 45) + "END";
                Assert.Equal(exp4b, WaitLine(s, M, exp4b));
                s.WriteInput("\x05\x15");
                Thread.Sleep(200);

                // 5) history recall + edit at the start of the line
                s.WriteInput("clear\r");
                Thread.Sleep(300);
                s.WriteInput("echo first_cmd\r");
                Thread.Sleep(300);
                s.WriteInput("\x1b[A"); // up
                Assert.Equal("echo first_cmd", WaitLine(s, M, "echo first_cmd"));
                s.WriteInput("\x01"); // Ctrl+A: start of line
                Type(s, "X", 2);
                Assert.Equal("Xecho first_cmd", WaitLine(s, M, "Xecho first_cmd"));
                s.WriteInput("\x05\x15");
            }
            finally
            {
                var t = new Thread(() => s.Dispose()) { IsBackground = true };
                t.Start();
                t.Join(3000);
                try { Directory.Delete(ws, true); } catch { }
            }
        }

        private static string Row(Vt100TerminalBuffer b, int r)
        {
            var sb = new StringBuilder();
            for (int c = 0; c < b.Cols; c++) { char ch = b.GetCell(r, c).Char; sb.Append(ch == '\0' ? ' ' : ch); }
            return sb.ToString().TrimEnd();
        }

        [Fact]
        public void InsertMode_Irm_ShiftsTheRestOfTheLineInsteadOfOverwriting()
        {
            var b = new Vt100TerminalBuffer(40, 6);
            b.ProcessText("echo hello world\x1b[6D");      // cursor before " world"
            b.ProcessText("\x1b[4hXYZ\x1b[4l");              // IRM on, type, IRM off
            Assert.Equal("echo helloXYZ world", Row(b, 0));
            Assert.False(b.InsertMode);
            b.ProcessText("!");                              // replace mode again: overwrites
            Assert.Equal("echo helloXYZ!world", Row(b, 0));
            b.ProcessText("\x1b[4h\u001bc");                 // RIS clears insert mode
            Assert.False(b.InsertMode);
        }

        [Fact]
        public void GrowingTheTerminal_DoesNotMoveTheCursorOnAGuess()
        {
            if (!IsUnix) return; // Windows ConPTY keeps its post-resize repaint heuristic
            var b = new Vt100TerminalBuffer(40, 8);
            b.ProcessText("user@host:~/proj$\r\n");          // a prompt-looking line, cursor at col 0 below it
            int row = b.CursorRow, col = b.CursorCol;
            b.Resize(60, 10);
            Assert.Equal(row, b.CursorRow);
            Assert.Equal(col, b.CursorCol);
            b.ProcessText("next output");
            Assert.Equal("user@host:~/proj$", Row(b, 0));    // not overwritten
        }

        [Fact]
        public void Zsh_LineEditing_ScreenMatchesTypedLine() => RunScenarios("/bin/zsh", new[] { "-f", "-i" });

        [Fact]
        public void Bash_LineEditing_ScreenMatchesTypedLine() => RunScenarios("/bin/bash", new[] { "--norc", "--noprofile", "-i" });
    }
}
