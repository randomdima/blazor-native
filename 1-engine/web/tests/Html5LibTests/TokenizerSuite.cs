using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlazorNative.Html.Tests
{
    /// <summary>
    /// html5lib-tests' tokenizer suite (its <c>tokenizer/README.md</c>): each test's input tokenized in each of its initial
    /// states, the tokens compared with the expected ones, adjacent character tokens merged. Parse errors are not compared:
    /// the tokenizer counts them only.
    /// </summary>
    internal static partial class TokenizerSuite
    {
        public static FileResult Run(string file, StringBuilder failures)
        {
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(file));
            string name = "tokenizer/" + Path.GetFileName(file);
            if (!json.RootElement.TryGetProperty("tests", out JsonElement tests))
                return new FileResult(name, 0, 0);
            int passed = 0, total = 0;
            foreach (JsonElement test in tests.EnumerateArray())
            {
                bool doubleEscaped = test.TryGetProperty("doubleEscaped", out JsonElement escaped) && escaped.GetBoolean();
                string input = Unescape(test.GetProperty("input").GetString(), doubleEscaped);
                string expected = Canonical(test.GetProperty("output"), doubleEscaped);
                string lastStartTag = test.TryGetProperty("lastStartTag", out JsonElement last) ? last.GetString() : null;
                string[] states = test.TryGetProperty("initialStates", out JsonElement initial) ? initial.EnumerateArray().Select(s => s.GetString()).ToArray() : ["Data state"];
                foreach (string state in states)
                {
                    total++;
                    string got;
                    try
                    {
                        got = Tokenize(input, state, lastStartTag);
                    }
                    catch (Exception e)
                    {
                        got = $"threw {e.GetType().Name}: {e.Message}";
                    }
                    if (got == expected)
                        passed++;
                    else
                        failures.Append($"## {name}: {test.GetProperty("description").GetString()} ({state})\n\n```\n{input}\n```\n\nexpected `{expected}`\n\ngot `{got}`\n\n");
                }
            }
            return new FileResult(name, passed, total);
        }

        private static string Tokenize(string input, string state, string lastStartTag)
        {
            var atoms = new AtomTable();
            var tokenizer = new HtmlTokenizer(atoms)
            {
                State = state switch
                {
                    "Data state" => TokenizerState.Data,
                    "PLAINTEXT state" => TokenizerState.Plaintext,
                    "RCDATA state" => TokenizerState.Rcdata,
                    "RAWTEXT state" => TokenizerState.Rawtext,
                    "Script data state" => TokenizerState.ScriptData,
                    "CDATA section state" => TokenizerState.CdataSection,
                    _ => throw new ArgumentException(state),
                },
            };
            if (lastStartTag != null)
                tokenizer.LastStartTag = atoms.Intern(lastStartTag);
            tokenizer.Append(input);
            tokenizer.Close();
            var tokens = new List<string>();
            var text = new StringBuilder();
            for (int guard = 0; guard < 100_000; guard++)
            {
                if (!tokenizer.Next(out HtmlToken token))
                    throw new InvalidOperationException("ran dry after close");
                if (token.Kind == HtmlTokenKind.Character)
                {
                    text.Append(token.Text);
                    continue;
                }
                if (text.Length > 0)
                {
                    tokens.Add($"[\"Character\",{Quote(text.ToString())}]");
                    text.Clear();
                }
                switch (token.Kind)
                {
                    case HtmlTokenKind.EndOfFile:
                        return "[" + string.Join(",", tokens) + "]";
                    case HtmlTokenKind.StartTag:
                        IEnumerable<string> attributes = Enumerable.Range(0, token.AttributeCount)
                            .Select(i => (Name: atoms.Name(token.AttributeNames[i]), Value: token.AttributeValues[i]))
                            .OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => $"{Quote(a.Name)}:{Quote(a.Value)}");
                        tokens.Add($"[\"StartTag\",{Quote(atoms.Name(token.Name))},{{{string.Join(",", attributes)}}}{(token.SelfClosing ? ",true" : "")}]");
                        // A test of one state continues in it: no tree builder switches it back.
                        break;
                    case HtmlTokenKind.EndTag:
                        tokens.Add($"[\"EndTag\",{Quote(atoms.Name(token.Name))}]");
                        break;
                    case HtmlTokenKind.Comment:
                        tokens.Add($"[\"Comment\",{Quote(token.Data)}]");
                        break;
                    case HtmlTokenKind.Doctype:
                        tokens.Add($"[\"DOCTYPE\",{Quote(token.Data)},{Quote(token.PublicId)},{Quote(token.SystemId)},{(token.ForceQuirks ? "false" : "true")}]");
                        break;
                }
            }
            throw new InvalidOperationException("no end of file");
        }

        /// <summary>The expected tokens as <see cref="Tokenize"/> writes them: adjacent character tokens merged, attributes sorted.</summary>
        private static string Canonical(JsonElement output, bool doubleEscaped)
        {
            var tokens = new List<string>();
            var text = new StringBuilder();
            foreach (JsonElement token in output.EnumerateArray())
            {
                string kind = token[0].GetString();
                if (kind == "Character")
                {
                    text.Append(Unescape(token[1].GetString(), doubleEscaped));
                    continue;
                }
                if (text.Length > 0)
                {
                    tokens.Add($"[\"Character\",{Quote(text.ToString())}]");
                    text.Clear();
                }
                string String(int index) => token[index].ValueKind == JsonValueKind.Null ? null : Unescape(token[index].GetString(), doubleEscaped);
                switch (kind)
                {
                    case "StartTag":
                        IEnumerable<string> attributes = token[2].EnumerateObject().Select(p => (Name: Unescape(p.Name, doubleEscaped), Value: Unescape(p.Value.GetString(), doubleEscaped)))
                            .OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => $"{Quote(a.Name)}:{Quote(a.Value)}");
                        bool selfClosing = token.GetArrayLength() > 3 && token[3].GetBoolean();
                        tokens.Add($"[\"StartTag\",{Quote(String(1))},{{{string.Join(",", attributes)}}}{(selfClosing ? ",true" : "")}]");
                        break;
                    case "EndTag":
                        tokens.Add($"[\"EndTag\",{Quote(String(1))}]");
                        break;
                    case "Comment":
                        tokens.Add($"[\"Comment\",{Quote(String(1))}]");
                        break;
                    case "DOCTYPE":
                        tokens.Add($"[\"DOCTYPE\",{Quote(String(1))},{Quote(String(2))},{Quote(String(3))},{(token[4].GetBoolean() ? "true" : "false")}]");
                        break;
                }
            }
            if (text.Length > 0)
                tokens.Add($"[\"Character\",{Quote(text.ToString())}]");
            return "[" + string.Join(",", tokens) + "]";
        }

        /// <summary>A doubly escaped test's <c>\uXXXX</c> sequences made the characters they stand for, lone surrogates included.</summary>
        private static string Unescape(string text, bool doubleEscaped)
            => doubleEscaped ? Escapes().Replace(text, m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString()) : text;

        [GeneratedRegex(@"\\u([0-9A-Fa-f]{4})")]
        private static partial Regex Escapes();

        /// <summary>A JSON string of <paramref name="text"/>, every character but printable ASCII escaped, so lone surrogates survive.</summary>
        internal static string Quote(string text)
        {
            if (text == null)
                return "null";
            var quoted = new StringBuilder("\"");
            foreach (char c in text)
            {
                if (c is >= ' ' and < (char)0x7F && c != '"' && c != '\\')
                    quoted.Append(c);
                else
                    quoted.Append($"\\u{(int)c:x4}");
            }
            return quoted.Append('"').ToString();
        }
    }
}
