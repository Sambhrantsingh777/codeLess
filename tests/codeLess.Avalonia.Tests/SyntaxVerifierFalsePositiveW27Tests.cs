using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// "False syntax errors": the agent's save-time verifier rejected valid files. node --check ran every .js file as
    /// CommonJS (ES modules without "import " / "export " text and JSX components failed), and Python was compiled with
    /// whichever python3 came first on PATH instead of the newest interpreter.
    /// </summary>
    public class SyntaxVerifierFalsePositiveW27Tests
    {
        private static bool HasNode
        {
            get
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                    using (var p = System.Diagnostics.Process.Start(psi)) { return p != null && p.WaitForExit(5000) && p.ExitCode == 0; }
                }
                catch { return false; }
            }
        }

        [Theory]
        [InlineData("esm-compact.js", "import{readFile}from\"node:fs\";export default readFile;\n")]
        [InlineData("esm-await.mjs", "const m = await import('node:path');\nexport const sep = m.sep;\n")]
        [InlineData("cjs-return.js", "if (process.env.X) return;\nmodule.exports = { a: 1 };\n")]
        [InlineData("component.js", "export default function App() {\n  return (\n    <div className=\"app\">\n      <Header title={`Hi`} />\n    </div>\n  );\n}\n")]
        [InlineData("plain-jsx.js", "const el = <span>{1 + 2}</span>;\nmodule.exports = el;\n")]
        public void ValidJavaScript_IsAccepted(string name, string code)
        {
            if (!HasNode) return;
            Assert.True(SyntaxVerifier.VerifyCodeSyntax("/w/" + name, code, out string err), name + ": " + err);
        }

        [Theory]
        [InlineData("broken.js", "function f( {\n  return 1;\n}\n")]
        [InlineData("broken-esm.mjs", "export const = 3;\n")]
        public void RealJavaScriptErrors_AreStillReported(string name, string code)
        {
            if (!HasNode) return;
            Assert.False(SyntaxVerifier.VerifyCodeSyntax("/w/" + name, code, out string err), name);
            Assert.False(string.IsNullOrWhiteSpace(err));
        }
    }
}
