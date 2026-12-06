using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Headless.XUnit;
using codeLess.AvaloniaApp;
using codeLess.Studio;
using Xunit;

#nullable enable

namespace codeLess.Avalonia.Tests;

/// <summary>
/// Opt-in false-positive hunt over a corpus of real, valid files (CODELESS_FP_CORPUS = file with one path per line;
/// report written to CODELESS_FP_REPORT). Runs the same checks as ZeroFalsePositivesW20FTests (live diagnostics,
/// unexpected red brackets, TextMate "invalid" scopes, SyntaxVerifier) but collects every hit instead of stopping.
/// Does nothing unless the variable is set, so CI is unaffected.
/// </summary>
[Collection("SequentialWorkbench")]
public class FalsePositiveCorpusSweep
{
    [AvaloniaFact]
    public void Sweep()
    {
        string? list = Environment.GetEnvironmentVariable("CODELESS_FP_CORPUS");
        if (string.IsNullOrEmpty(list) || !File.Exists(list)) return;
        string report = Environment.GetEnvironmentVariable("CODELESS_FP_REPORT") ?? Path.Combine(Path.GetTempPath(), "codeless-fp-report.txt");
        var sb = new StringBuilder();
        var perCategory = new Dictionary<string, int>();
        Coverage.Clear();
        int files = 0;
        foreach (string path in File.ReadAllLines(list).Where(p => p.Length > 0))
        {
            string content;
            try { content = File.ReadAllText(path); } catch { continue; }
            files++;
            List<string> hits;
            try { hits = Check(path, content); }
            catch (Exception ex) { hits = new List<string> { "CRASH " + ex.GetType().Name + ": " + ex.Message }; }
            foreach (string h in hits)
            {
                string cat = h.Split(' ')[0];
                perCategory[cat] = perCategory.TryGetValue(cat, out int n) ? n + 1 : 1;
                sb.AppendLine(Path.GetExtension(path) + "\t" + path + "\t" + h);
            }
        }
        var head = new StringBuilder();
        head.AppendLine("files=" + files + " " + string.Join(" ", perCategory.Select(kv => kv.Key + "=" + kv.Value)));
        head.AppendLine("coverage (ext files brackets textmate): " + string.Join("  ", Coverage.OrderBy(k => k.Key).Select(kv => kv.Key + " " + kv.Value[0] + "/" + kv.Value[1] + "/" + kv.Value[2])));
        File.WriteAllText(report, head.ToString() + sb);
    }

    private static List<string> Check(string path, string content)
    {
        var hits = new List<string>();
        string normalized = content.Replace("\r\n", "\n");
        var buf = new EditorTabBuffer
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            Content = normalized,
            Lines = new List<string>(normalized.Split('\n'))
        };
        LlmHarnessAndAgentEngine.AnalyzeBufferAstAndDiagnostics(buf);
        foreach (var d in buf.Diagnostics.Take(2))
            hits.Add("DIAG L" + d.Line + ":" + d.Column + " [" + d.Severity + "] " + d.Message);

        string? scope = TextMateGrammarRegistry.Shared.GetScopeForFile(buf.FilePath);
        if (scope != null) TextMateGrammarRegistry.Shared.GetCompiled(scope, true);
        var session = EditorSyntaxSession.For(buf);
        session.Prepare(buf);
        int last = Math.Max(0, buf.Lines.Count - 1);
        session.Brackets.EnsureValid(buf.Lines, last, 0);
        bool fullTm = buf.Lines.Count <= 3000;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!Coverage.TryGetValue(ext, out var cov)) Coverage[ext] = cov = new int[3];
        cov[0]++; if (session.Brackets.Profile.Enabled) cov[1]++; if (session.TextMate != null) cov[2]++;
        if (session.TextMate != null && fullTm) session.TextMate.EnsureValid(buf.Lines, last, 0);

        int bracketHits = 0, tmHits = 0;
        for (int line = 0; line < buf.Lines.Count; line++)
        {
            string text = buf.Lines[line] ?? "";
            if (session.Brackets.Profile.Enabled && bracketHits < 1)
            {
                var bd = session.Brackets.GetLine(buf.Lines, line, 0);
                for (int k = 0; k < bd.Count; k++)
                {
                    if (bd.Levels[k] < 0)
                    {
                        hits.Add("BRACKET L" + (line + 1) + ":" + (bd.Cols[k] + 1) + " '" + bd.Chars[k] + "' | " + Trim(text));
                        bracketHits++;
                        break;
                    }
                }
            }
            if (session.TextMate != null && fullTm && Environment.GetEnvironmentVariable("CODELESS_FP_DUMP") == "1")
            {
                TmLineTokens dt = session.TextMate.GetTokens(buf.Lines, line, 0, 0, out bool _);
                if (dt != null)
                    for (int i = 0; i < dt.Count; i++)
                    {
                        int s0 = Math.Min(dt.Starts[i], text.Length), e0 = Math.Min(dt.EndOf(i), text.Length);
                        var names = new List<string>();
                        for (TmScopeStack? c = dt.Scopes[i]; c != null; c = c.Parent) names.Insert(0, c.Scope);
                        hits.Add("TOKEN L" + (line + 1) + " '" + text.Substring(s0, Math.Max(0, e0 - s0)) + "' " + string.Join(" > ", names.Skip(1)));
                    }
            }
            if (session.TextMate != null && fullTm && tmHits < 1)
            {
                TmLineTokens toks = session.TextMate.GetTokens(buf.Lines, line, 0, 0, out bool _);
                if (toks == null) continue;
                for (int i = 0; i < toks.Count && tmHits < 1; i++)
                {
                    for (TmScopeStack? cur = toks.Scopes[i]; cur != null; cur = cur.Parent)
                    {
                        string sc = cur.Scope;
                        if (sc != null && (sc.StartsWith("invalid.", StringComparison.Ordinal) || sc == "invalid"))
                        {
                            int s = Math.Min(toks.Starts[i], text.Length), e = Math.Min(toks.EndOf(i), text.Length);
                            hits.Add("TEXTMATE L" + (line + 1) + " " + sc + " '" + text.Substring(s, Math.Max(0, e - s)) + "' | " + Trim(text));
                            tmHits++;
                            break;
                        }
                    }
                }
            }
        }

        if (!SyntaxVerifier.VerifyCodeSyntax(path, normalized, out string err, allowExternalProcess: false))
            hits.Add("VERIFIER " + Trim(err ?? ""));
        return hits;
    }

    private static readonly Dictionary<string, int[]> Coverage = new Dictionary<string, int[]>();

    private static string Trim(string s)
    {
        s = s.Replace("\t", " ").Replace("\n", " ⏎ ");
        return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
    }
}
