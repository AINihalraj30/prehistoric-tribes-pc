// JAR -> C# transpiler for Prehistoric Tribes (J2ME, MIDP-2.0 / CLDC-1.0).
// Original code for the Prehistoric Tribes PC project (MIT).
//
// Translates the game's JVM bytecode into C# that runs on top of the
// project's own J2ME runtime (J2MERuntime.cs). Each JVM local/stack slot is
// modelled as a trio of C# variables (int/long/object); methods without
// exception handlers are emitted as straight-line code with goto labels,
// methods with handlers as a pc-driven switch inside a try/catch loop.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace PtPort.Transpiler {

public static class JarTranspiler {
    const string NL = "\r\n";

    public static string Transpile(string jarPath) {
        return Transpile(File.ReadAllBytes(jarPath), Path.GetFileName(jarPath));
    }

    public static string Transpile(byte[] jarBytes, string jarName) {
        var classes = new List<ClassFile>();
        string mainClass = null;
        using (var ms = new MemoryStream(jarBytes))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read)) {
            foreach (var e in zip.Entries) {
                if (e.FullName.EndsWith(".class", StringComparison.Ordinal)) {
                    classes.Add(ClassFile.Parse(ReadAll(e)));
                } else if (e.FullName == "META-INF/MANIFEST.MF") {
                    string mf = Encoding.UTF8.GetString(ReadAll(e));
                    foreach (string raw in mf.Split('\n')) {
                        string line = raw.Trim();
                        if (line.StartsWith("MIDlet-1:", StringComparison.Ordinal)) {
                            string[] parts = line.Substring(9).Split(',');
                            if (parts.Length >= 3) mainClass = parts[2].Trim();
                        }
                    }
                }
            }
        }
        // MIDlet class first, the rest in archive order.
        if (mainClass != null) {
            var mc = classes.FirstOrDefault(c => c.Name == mainClass);
            if (mc != null) { classes.Remove(mc); classes.Insert(0, mc); }
        }
        var ctx = new Context(classes);
        int methodCount = classes.Sum(c => c.Methods.Count(m => m.Code != null && m.Name != "<init>" || m.Name == "<init>" && m.Code != null));
        var sb = new StringBuilder();
        sb.Append("// Auto-transpiled from " + jarName + " (" + classes.Count + " classes, " + CountMethods(classes) + " methods)" + NL);
        sb.Append("#pragma warning disable 0162, 0164, 0219" + NL);
        sb.Append("using System;" + NL);
        sb.Append(NL);
        for (int ci = 0; ci < classes.Count; ci++) {
            if (ci > 0) sb.Append(NL);
            new ClassEmitter(ctx, classes[ci], sb).Emit();
        }
        return sb.ToString();
    }

    static int CountMethods(List<ClassFile> classes) {
        int n = 0;
        foreach (var c in classes) foreach (var m in c.Methods) if (m.Code != null) n++;
        return n;
    }

    static byte[] ReadAll(ZipArchiveEntry e) {
        using (var s = e.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); return ms.ToArray(); }
    }

    // ------------------------------------------------------------------
    internal sealed class Context {
        public readonly Dictionary<string, ClassFile> Classes = new Dictionary<string, ClassFile>();
        public Context(List<ClassFile> cs) { foreach (var c in cs) Classes[c.Name] = c; }
        public bool IsGameClass(string n) { return Classes.ContainsKey(n); }
    }

    // ------------------------------------------------------------------
    // Type helpers
    internal static List<string> ParseArgs(string desc, out string ret) {
        var list = new List<string>();
        int i = 1;
        while (desc[i] != ')') {
            int start = i;
            while (desc[i] == '[') i++;
            if (desc[i] == 'L') i = desc.IndexOf(';', i);
            i++;
            list.Add(desc.Substring(start, i - start));
        }
        ret = desc.Substring(i + 1);
        return list;
    }

    // 'i' (int-like), 'l' (long), 'a' (reference), 'v' (void)
    internal static char Kind(string t) {
        switch (t[0]) {
            case 'J': return 'l';
            case 'V': return 'v';
            case 'L': case '[': return 'a';
            case 'F': case 'D': throw new NotSupportedException("floating point types are not supported");
            default: return 'i';
        }
    }

    internal static string Mangle(string s) {
        var sb = new StringBuilder();
        foreach (char ch in s) {
            switch (ch) {
                case '(': case ')': case '/': case ';': case '<': sb.Append('_'); break;
                case '>': break;
                case '[': sb.Append("Arr_"); break;
                case '$': sb.Append('_'); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    internal static string FieldName(string name, string desc) { return "f_" + Mangle(name) + "__" + Mangle(desc); }
    internal static string MethodName(string name, string desc) { return "m_" + Mangle(name) + "__" + Mangle(desc); }

    static readonly Dictionary<string, string> DeclTypes = new Dictionary<string, string> {
        { "java/lang/String", "string" },
        { "java/lang/Object", "object" },
        { "javax/microedition/lcdui/Display", "JDisplay" },
        { "javax/microedition/lcdui/Graphics", "JGraphics" },
        { "javax/microedition/lcdui/Image", "JImage" },
        { "javax/microedition/media/Player", "JPlayer" },
        { "javax/microedition/media/control/VolumeControl", "JVolumeControl" },
        { "java/util/Random", "JRandom" },
    };

    // C# type used for declarations (fields, parameters, return values).
    internal static string CsType(Context ctx, string t) {
        switch (t[0]) {
            case 'I': case 'Z': case 'C': return "int";
            case 'B': return "sbyte";
            case 'S': return "short";
            case 'J': return "long";
            case 'V': return "void";
            case '[':
                if (t.Length == 2) {
                    switch (t[1]) {
                        case 'B': case 'Z': return "sbyte[]";
                        case 'S': return "short[]";
                        case 'I': case 'C': return "int[]";
                        case 'J': return "long[]";
                    }
                }
                return "object[]";
            case 'L': {
                string n = t.Substring(1, t.Length - 2);
                if (ctx.IsGameClass(n)) return n;
                string m;
                if (DeclTypes.TryGetValue(n, out m)) return m;
                return "object";
            }
        }
        throw new NotSupportedException("type " + t);
    }

    static readonly Dictionary<string, string> ApiTypes = new Dictionary<string, string> {
        { "java/lang/String", "string" },
        { "java/lang/StringBuffer", "JStringBuffer" },
        { "java/lang/Thread", "JThread" },
        { "java/util/Random", "JRandom" },
        { "java/io/InputStream", "JInputStream" },
        { "java/io/ByteArrayInputStream", "JInputStream" },
        { "java/io/DataInputStream", "JInputStream" },
        { "java/io/OutputStream", "JOutputStream" },
        { "java/io/ByteArrayOutputStream", "JOutputStream" },
        { "java/io/DataOutputStream", "JOutputStream" },
        { "javax/microedition/lcdui/Canvas", "JCanvas" },
        { "javax/microedition/lcdui/Display", "JDisplay" },
        { "javax/microedition/lcdui/Displayable", "JDisplayable" },
        { "javax/microedition/lcdui/Graphics", "JGraphics" },
        { "javax/microedition/lcdui/Image", "JImage" },
        { "javax/microedition/midlet/MIDlet", "JMidlet" },
        { "javax/microedition/rms/RecordStore", "JRecordStore" },
        { "javax/microedition/media/Manager", "JManager" },
        { "javax/microedition/media/Player", "JPlayer" },
        { "javax/microedition/media/Controllable", "JPlayer" },
        { "javax/microedition/media/control/VolumeControl", "JVolumeControl" },
    };

    internal static string ApiType(string javaName) {
        string m;
        if (ApiTypes.TryGetValue(javaName, out m)) return m;
        return null;
    }

    internal static string Pascal(string n) { return char.ToUpperInvariant(n[0]) + n.Substring(1); }

    internal static string Lit(string s) {
        var sb = new StringBuilder("\"");
        foreach (char ch in s) {
            switch (ch) {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (ch < 0x20 || ch > 0x7E) sb.Append("\\u" + ((int)ch).ToString("X4"));
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    // ------------------------------------------------------------------
    internal sealed class ClassEmitter {
        readonly Context _ctx; readonly ClassFile _cf; readonly StringBuilder _sb;
        public ClassEmitter(Context ctx, ClassFile cf, StringBuilder sb) { _ctx = ctx; _cf = cf; _sb = sb; }

        static readonly HashSet<string> Overrides = new HashSet<string> {
            "startApp()V", "pauseApp()V", "destroyApp(Z)V",
            "paint(Ljavax/microedition/lcdui/Graphics;)V", "keyPressed(I)V", "keyReleased(I)V",
            "hideNotify()V", "showNotify()V",
        };

        public void Emit() {
            var bases = new List<string>();
            string sup = _cf.SuperName;
            if (sup != null && sup != "java/lang/Object") {
                if (_ctx.IsGameClass(sup)) bases.Add(sup);
                else { string t = ApiType(sup); if (t != null) bases.Add(t); }
            }
            foreach (var itf in _cf.Interfaces) if (itf == "java/lang/Runnable") bases.Add("JRunnable");
            _sb.Append("public class " + _cf.Name + (bases.Count > 0 ? " : " + string.Join(", ", bases) : "") + " {" + NL);
            _sb.Append("    public " + _cf.Name + "() {}" + NL);
            foreach (var f in _cf.Fields) {
                _sb.Append("    public " + (f.IsStatic ? "static " : "") + CsType(_ctx, f.Desc) + " " + FieldName(f.Name, f.Desc) + ";" + NL);
            }
            foreach (var m in _cf.Methods) {
                if (m.Code == null) continue;
                new MethodEmitter(_ctx, _cf, m, _sb, Overrides.Contains(m.Name + m.Desc)).Emit();
            }
            _sb.Append("}" + NL);
        }
    }

    // ------------------------------------------------------------------
    internal sealed class MethodEmitter {
        readonly Context _ctx; readonly ClassFile _cf; readonly MethodInfo _m; readonly StringBuilder _sb;
        readonly bool _override;
        List<Insn> _insns;
        Dictionary<int, int> _index;      // pc -> insn index
        char[][] _stackIn;                // stack kinds at insn entry
        HashSet<int> _targets;
        bool _switchMode;
        string _ind;
        string _retType;

        public MethodEmitter(Context ctx, ClassFile cf, MethodInfo m, StringBuilder sb, bool ovr) {
            _ctx = ctx; _cf = cf; _m = m; _sb = sb; _override = ovr;
        }

        void Line(string s) { _sb.Append(_ind).Append(s).Append(NL); }

        public void Emit() {
            string ret;
            var args = ParseArgs(_m.Desc, out ret);
            _retType = ret;
            bool clinit = _m.Name == "<clinit>";
            if (clinit) {
                _sb.Append("    static " + _cf.Name + "() {" + NL);
            } else {
                var ps = new List<string>();
                for (int i = 0; i < args.Count; i++) ps.Add(CsType(_ctx, args[i]) + " a_" + i);
                string mods = "public " + (_m.IsStatic ? "static " : "") + (_override ? "override " : "");
                _sb.Append("    " + mods + CsType(_ctx, ret) + " " + MethodName(_m.Name, _m.Desc) + "(" + string.Join(", ", ps) + ") {" + NL);
            }
            _ind = "        ";
            for (int i = 0; i < _m.MaxLocals + 2; i++) Line("int l" + i + "_i = 0; long l" + i + "_l = 0L; object l" + i + "_a = null;");
            for (int i = 0; i < _m.MaxStack + 4; i++) Line("int s" + i + "_i = 0; long s" + i + "_l = 0L; object s" + i + "_a = null;");
            int slot = 0;
            if (!_m.IsStatic) { Line("l0_a = this;"); slot = 1; }
            for (int i = 0; i < args.Count; i++) {
                char k = Kind(args[i]);
                if (k == 'i') Line("l" + slot + "_i = (int)a_" + i + ";");
                else if (k == 'l') Line("l" + slot + "_l = a_" + i + ";");
                else Line("l" + slot + "_a = a_" + i + ";");
                slot += k == 'l' ? 2 : 1;
            }

            _insns = Bytecode.Decode(_m.Code);
            _index = new Dictionary<int, int>();
            for (int i = 0; i < _insns.Count; i++) _index[_insns[i].Pc] = i;
            _targets = new HashSet<int>();
            foreach (var ins in _insns) {
                if (IsBranch(ins.Op)) _targets.Add(ins.A);
                if (ins.Op == 0xaa || ins.Op == 0xab) { _targets.Add(ins.Default); foreach (int t in ins.Targets) _targets.Add(t); }
            }
            Simulate();
            _switchMode = _m.Exceptions.Count > 0;
            if (_switchMode) EmitSwitchMode(); else EmitGotoMode();
            _sb.Append("    }" + NL);
        }

        static bool IsBranch(int op) { return (op >= 0x99 && op <= 0xa7) || op == 0xc6 || op == 0xc7; }

        // ---------------- stack kind simulation ----------------
        void Simulate() {
            _stackIn = new char[_insns.Count][];
            var work = new Stack<int>();
            _stackIn[0] = new char[0];
            work.Push(0);
            foreach (var ex in _m.Exceptions) {
                int hi = _index[ex.HandlerPc];
                if (_stackIn[hi] == null) { _stackIn[hi] = new[] { 'a' }; work.Push(hi); }
            }
            while (work.Count > 0) {
                int idx = work.Pop();
                var ins = _insns[idx];
                var st = new List<char>(_stackIn[idx]);
                Effect(ins, st);
                foreach (int succ in Successors(idx)) {
                    if (_stackIn[succ] == null) { _stackIn[succ] = st.ToArray(); work.Push(succ); }
                }
            }
        }

        IEnumerable<int> Successors(int idx) {
            var ins = _insns[idx];
            int op = ins.Op;
            if (op == 0xa7) { yield return _index[ins.A]; yield break; }
            if (op == 0xaa || op == 0xab) {
                yield return _index[ins.Default];
                foreach (int t in ins.Targets) yield return _index[t];
                yield break;
            }
            if ((op >= 0xac && op <= 0xb1) || op == 0xbf) yield break;
            if (IsBranch(op)) yield return _index[ins.A];
            if (idx + 1 < _insns.Count) yield return idx + 1;
        }

        static void Pop(List<char> st, int n) { st.RemoveRange(st.Count - n, n); }

        void Effect(Insn ins, List<char> st) {
            int op = ins.Op;
            string o, n, d, ret;
            switch (op) {
                case 0x00: break;
                case 0x01: st.Add('a'); break;
                case 0x02: case 0x03: case 0x04: case 0x05: case 0x06: case 0x07: case 0x08:
                case 0x10: case 0x11: st.Add('i'); break;
                case 0x09: case 0x0a: st.Add('l'); break;
                case 0x12: case 0x13: st.Add(_cf.Cp[ins.A].Tag == 8 ? 'a' : 'i'); break;
                case 0x14: st.Add('l'); break;
                case 0x15: st.Add('i'); break;
                case 0x16: st.Add('l'); break;
                case 0x19: st.Add('a'); break;
                case 0x1a: case 0x1b: case 0x1c: case 0x1d: st.Add('i'); break;
                case 0x1e: case 0x1f: case 0x20: case 0x21: st.Add('l'); break;
                case 0x2a: case 0x2b: case 0x2c: case 0x2d: st.Add('a'); break;
                case 0x2e: case 0x33: case 0x34: case 0x35: Pop(st, 2); st.Add('i'); break;
                case 0x2f: Pop(st, 2); st.Add('l'); break;
                case 0x32: Pop(st, 2); st.Add('a'); break;
                case 0x36: case 0x37: case 0x3a:
                case 0x3b: case 0x3c: case 0x3d: case 0x3e:
                case 0x3f: case 0x40: case 0x41: case 0x42:
                case 0x4b: case 0x4c: case 0x4d: case 0x4e: Pop(st, 1); break;
                case 0x4f: case 0x50: case 0x53: case 0x54: case 0x55: case 0x56: Pop(st, 3); break;
                case 0x57: Pop(st, 1); break;
                case 0x58: if (st[st.Count - 1] == 'l') Pop(st, 1); else Pop(st, 2); break;
                case 0x59: st.Add(st[st.Count - 1]); break;
                case 0x5a: { char v1 = st[st.Count - 1]; st.Insert(st.Count - 2, v1); break; }
                case 0x5b: {
                    char v1 = st[st.Count - 1];
                    if (st[st.Count - 2] == 'l') st.Insert(st.Count - 2, v1); else st.Insert(st.Count - 3, v1);
                    break;
                }
                case 0x5c:
                    if (st[st.Count - 1] == 'l') st.Add('l');
                    else { char a = st[st.Count - 2], b = st[st.Count - 1]; st.Add(a); st.Add(b); }
                    break;
                case 0x5d: {
                    if (st[st.Count - 1] == 'l') st.Insert(st.Count - 2, 'l');
                    else { char a = st[st.Count - 2], b = st[st.Count - 1]; st.Insert(st.Count - 3, b); st.Insert(st.Count - 4, a); }
                    break;
                }
                case 0x5e: throw new NotSupportedException("dup2_x2");
                case 0x5f: { char a = st[st.Count - 1]; st[st.Count - 1] = st[st.Count - 2]; st[st.Count - 2] = a; break; }
                case 0x60: case 0x64: case 0x68: case 0x6c: case 0x70:
                case 0x78: case 0x7a: case 0x7c: case 0x7e: case 0x80: case 0x82: Pop(st, 2); st.Add('i'); break;
                case 0x61: case 0x65: case 0x69: case 0x6d: case 0x71: case 0x7f: case 0x81: case 0x83: Pop(st, 2); st.Add('l'); break;
                case 0x79: case 0x7b: case 0x7d: Pop(st, 2); st.Add('l'); break;
                case 0x74: break;
                case 0x75: break;
                case 0x84: break;
                case 0x85: Pop(st, 1); st.Add('l'); break;
                case 0x88: Pop(st, 1); st.Add('i'); break;
                case 0x91: case 0x92: case 0x93: break;
                case 0x94: Pop(st, 2); st.Add('i'); break;
                case 0x99: case 0x9a: case 0x9b: case 0x9c: case 0x9d: case 0x9e: case 0xc6: case 0xc7: Pop(st, 1); break;
                case 0x9f: case 0xa0: case 0xa1: case 0xa2: case 0xa3: case 0xa4: case 0xa5: case 0xa6: Pop(st, 2); break;
                case 0xa7: break;
                case 0xaa: case 0xab: Pop(st, 1); break;
                case 0xac: case 0xad: case 0xb0: Pop(st, 1); break;
                case 0xb1: break;
                case 0xb2: _cf.MemberRef(ins.A, out o, out n, out d); st.Add(Kind(d)); break;
                case 0xb3: Pop(st, 1); break;
                case 0xb4: _cf.MemberRef(ins.A, out o, out n, out d); Pop(st, 1); st.Add(Kind(d)); break;
                case 0xb5: Pop(st, 2); break;
                case 0xb6: case 0xb7: case 0xb8: case 0xb9: {
                    _cf.MemberRef(ins.A, out o, out n, out d);
                    var a = ParseArgs(d, out ret);
                    Pop(st, a.Count + (op == 0xb8 ? 0 : 1));
                    char k = Kind(ret);
                    if (k != 'v') st.Add(k);
                    break;
                }
                case 0xbb: st.Add('a'); break;
                case 0xbc: case 0xbd: Pop(st, 1); st.Add('a'); break;
                case 0xbe: Pop(st, 1); st.Add('i'); break;
                case 0xbf: Pop(st, 1); break;
                case 0xc0: break;
                case 0xc1: Pop(st, 1); st.Add('i'); break;
                case 0xc2: case 0xc3: Pop(st, 1); break;
                case 0xc5: Pop(st, ins.B); st.Add('a'); break;
                default: throw new NotSupportedException("opcode 0x" + op.ToString("X2") + " in " + _cf.Name + "." + _m.Name);
            }
        }

        // ---------------- emission ----------------
        void EmitGotoMode() {
            _ind = "        ";
            Line("L_0: ;");
            for (int i = 0; i < _insns.Count; i++) {
                var ins = _insns[i];
                if (_stackIn[i] == null) continue; // unreachable
                if (ins.Pc != 0 && _targets.Contains(ins.Pc)) Line("L_" + ins.Pc + ": ;");
                foreach (string s in Translate(i)) Line(s);
            }
        }

        void EmitSwitchMode() {
            _ind = "        ";
            Line("int _pc = 0;");
            Line("while (true) {");
            Line("    try {");
            Line("        switch (_pc) {");
            for (int i = 0; i < _insns.Count; i++) {
                var ins = _insns[i];
                if (_stackIn[i] == null) continue;
                _ind = "                ";
                Line("case " + ins.Pc + ": _pc = " + ins.Pc + ";");
                _ind = "                    ";
                foreach (string s in Translate(i)) Line(s);
                if (FallsThrough(ins.Op) && i + 1 < _insns.Count) Line("goto case " + _insns[i + 1].Pc + ";");
            }
            _ind = "                    ";
            string rt = CsType(_ctx, _retType);
            Line(rt == "void" ? "default: return;" : "default: return default(" + rt + ");");
            _ind = "        ";
            Line("        }");
            Line("    } catch (System.Exception _ex) {");
            Line("        if (JRuntime.DebugExceptions) System.Console.WriteLine(\"[" + _cf.Name + "." + (_m.Name == "<clinit>" ? "m__clinit____V" : MethodName(_m.Name, _m.Desc)) + " @\" + _pc + \"] \" + _ex.GetType().Name + \": \" + _ex.Message);");
            foreach (var ex in _m.Exceptions)
                Line("        if (_pc >= " + ex.StartPc + " && _pc < " + ex.EndPc + ") { s0_a = _ex; _pc = " + ex.HandlerPc + "; continue; }");
            Line("        throw;");
            Line("    }");
            Line("}");
        }

        static bool FallsThrough(int op) {
            if (op == 0xa7 || op == 0xaa || op == 0xab) return false;
            if ((op >= 0xac && op <= 0xb1) || op == 0xbf) return false;
            return true;
        }

        string Jump(int target) { return _switchMode ? "goto case " + target + ";" : "goto L_" + target + ";"; }

        static string S(int i, char k) { return "s" + i + "_" + k; }
        static string L(int i, char k) { return "l" + i + "_" + k; }

        static readonly string[] IfOps = { "==", "!=", "<", ">=", ">", "<=" };

        List<string> Translate(int idx) {
            var ins = _insns[idx];
            var st = _stackIn[idx];
            int d = st.Length;          // depth before
            int op = ins.Op;
            var r = new List<string>();
            string o, n, desc;
            switch (op) {
                case 0x00: break;
                case 0x01: r.Add(S(d, 'a') + " = null;"); break;
                case 0x02: case 0x03: case 0x04: case 0x05: case 0x06: case 0x07: case 0x08:
                    r.Add(S(d, 'i') + " = " + (op - 0x03) + ";"); break;
                case 0x09: case 0x0a: r.Add(S(d, 'l') + " = " + (op - 0x09) + "L;"); break;
                case 0x10: case 0x11: r.Add(S(d, 'i') + " = " + ins.A + ";"); break;
                case 0x12: case 0x13: {
                    var c = _cf.Cp[ins.A];
                    if (c.Tag == 8) r.Add(S(d, 'a') + " = " + Lit(_cf.Utf(c.A)) + ";");
                    else if (c.Tag == 3) r.Add(S(d, 'i') + " = " + c.IntValue + ";");
                    else throw new NotSupportedException("ldc tag " + c.Tag);
                    break;
                }
                case 0x14: r.Add(S(d, 'l') + " = " + _cf.Cp[ins.A].LongValue + "L;"); break;
                case 0x15: r.Add(S(d, 'i') + " = " + L(ins.A, 'i') + ";"); break;
                case 0x16: r.Add(S(d, 'l') + " = " + L(ins.A, 'l') + ";"); break;
                case 0x19: r.Add(S(d, 'a') + " = " + L(ins.A, 'a') + ";"); break;
                case 0x1a: case 0x1b: case 0x1c: case 0x1d: r.Add(S(d, 'i') + " = " + L(op - 0x1a, 'i') + ";"); break;
                case 0x1e: case 0x1f: case 0x20: case 0x21: r.Add(S(d, 'l') + " = " + L(op - 0x1e, 'l') + ";"); break;
                case 0x2a: case 0x2b: case 0x2c: case 0x2d: r.Add(S(d, 'a') + " = " + L(op - 0x2a, 'a') + ";"); break;
                case 0x2e: r.Add(S(d - 2, 'i') + " = ((int[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "];"); break;
                case 0x2f: r.Add(S(d - 2, 'l') + " = ((long[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "];"); break;
                case 0x32: r.Add(S(d - 2, 'a') + " = ((object[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "];"); break;
                case 0x33: r.Add(S(d - 2, 'i') + " = (int)(((sbyte[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "]);"); break;
                case 0x34: r.Add(S(d - 2, 'i') + " = (int)(((int[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "]);"); break;
                case 0x35: r.Add(S(d - 2, 'i') + " = (int)(((short[])" + S(d - 2, 'a') + ")[" + S(d - 1, 'i') + "]);"); break;
                case 0x36: r.Add(L(ins.A, 'i') + " = " + S(d - 1, 'i') + ";"); break;
                case 0x37: r.Add(L(ins.A, 'l') + " = " + S(d - 1, 'l') + ";"); break;
                case 0x3a: r.Add(L(ins.A, 'a') + " = " + S(d - 1, 'a') + ";"); break;
                case 0x3b: case 0x3c: case 0x3d: case 0x3e: r.Add(L(op - 0x3b, 'i') + " = " + S(d - 1, 'i') + ";"); break;
                case 0x3f: case 0x40: case 0x41: case 0x42: r.Add(L(op - 0x3f, 'l') + " = " + S(d - 1, 'l') + ";"); break;
                case 0x4b: case 0x4c: case 0x4d: case 0x4e: r.Add(L(op - 0x4b, 'a') + " = " + S(d - 1, 'a') + ";"); break;
                case 0x4f: r.Add("((int[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = " + S(d - 1, 'i') + ";"); break;
                case 0x50: r.Add("((long[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = " + S(d - 1, 'l') + ";"); break;
                case 0x53: r.Add("((object[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = " + S(d - 1, 'a') + ";"); break;
                case 0x54: r.Add("((sbyte[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = (sbyte)" + S(d - 1, 'i') + ";"); break;
                case 0x55: r.Add("((int[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = " + S(d - 1, 'i') + ";"); break;
                case 0x56: r.Add("((short[])" + S(d - 3, 'a') + ")[" + S(d - 2, 'i') + "] = (short)" + S(d - 1, 'i') + ";"); break;
                case 0x57: case 0x58: break;
                case 0x59: { char k = st[d - 1]; r.Add(S(d, k) + " = " + S(d - 1, k) + ";"); break; }
                case 0x5a: { // dup_x1: v2 v1 -> v1 v2 v1
                    char k1 = st[d - 1], k2 = st[d - 2];
                    r.Add(S(d, k1) + " = " + S(d - 1, k1) + ";");
                    r.Add(S(d - 1, k2) + " = " + S(d - 2, k2) + ";");
                    r.Add(S(d - 2, k1) + " = " + S(d, k1) + ";");
                    break;
                }
                case 0x5b: { // dup_x2
                    char k1 = st[d - 1];
                    if (st[d - 2] == 'l') {
                        char k2 = st[d - 2];
                        r.Add(S(d, k1) + " = " + S(d - 1, k1) + ";");
                        r.Add(S(d - 1, k2) + " = " + S(d - 2, k2) + ";");
                        r.Add(S(d - 2, k1) + " = " + S(d, k1) + ";");
                    } else {
                        char k2 = st[d - 2], k3 = st[d - 3];
                        r.Add(S(d, k1) + " = " + S(d - 1, k1) + ";");
                        r.Add(S(d - 1, k2) + " = " + S(d - 2, k2) + ";");
                        r.Add(S(d - 2, k3) + " = " + S(d - 3, k3) + ";");
                        r.Add(S(d - 3, k1) + " = " + S(d, k1) + ";");
                    }
                    break;
                }
                case 0x5c: { // dup2
                    if (st[d - 1] == 'l') r.Add(S(d, 'l') + " = " + S(d - 1, 'l') + ";");
                    else {
                        char a = st[d - 2], b = st[d - 1];
                        r.Add(S(d, a) + " = " + S(d - 2, a) + ";");
                        r.Add(S(d + 1, b) + " = " + S(d - 1, b) + ";");
                    }
                    break;
                }
                case 0x5d: { // dup2_x1
                    if (st[d - 1] == 'l') {
                        char k2 = st[d - 2];
                        r.Add(S(d, 'l') + " = " + S(d - 1, 'l') + ";");
                        r.Add(S(d - 1, k2) + " = " + S(d - 2, k2) + ";");
                        r.Add(S(d - 2, 'l') + " = " + S(d, 'l') + ";");
                    } else {
                        char b = st[d - 1], a = st[d - 2], c = st[d - 3];
                        r.Add(S(d + 1, b) + " = " + S(d - 1, b) + ";");
                        r.Add(S(d, a) + " = " + S(d - 2, a) + ";");
                        r.Add(S(d - 1, c) + " = " + S(d - 3, c) + ";");
                        r.Add(S(d - 2, b) + " = " + S(d + 1, b) + ";");
                        r.Add(S(d - 3, a) + " = " + S(d, a) + ";");
                    }
                    break;
                }
                case 0x5f: {
                    char a = st[d - 2], b = st[d - 1];
                    r.Add(S(d, a) + " = " + S(d - 2, a) + ";");
                    r.Add(S(d - 2, b) + " = " + S(d - 1, b) + ";");
                    r.Add(S(d - 1, a) + " = " + S(d, a) + ";");
                    break;
                }
                case 0x60: Bin(r, d, "+", 'i'); break;
                case 0x61: Bin(r, d, "+", 'l'); break;
                case 0x64: Bin(r, d, "-", 'i'); break;
                case 0x65: Bin(r, d, "-", 'l'); break;
                case 0x68: Bin(r, d, "*", 'i'); break;
                case 0x69: Bin(r, d, "*", 'l'); break;
                case 0x6c: Bin(r, d, "/", 'i'); break;
                case 0x6d: Bin(r, d, "/", 'l'); break;
                case 0x70: Bin(r, d, "%", 'i'); break;
                case 0x71: Bin(r, d, "%", 'l'); break;
                case 0x74: r.Add(S(d - 1, 'i') + " = -" + S(d - 1, 'i') + ";"); break;
                case 0x75: r.Add(S(d - 1, 'l') + " = -" + S(d - 1, 'l') + ";"); break;
                case 0x78: Bin(r, d, "<<", 'i'); break;
                case 0x7a: Bin(r, d, ">>", 'i'); break;
                case 0x7c: r.Add(S(d - 2, 'i') + " = (int)((uint)" + S(d - 2, 'i') + " >> " + S(d - 1, 'i') + ");"); break;
                case 0x79: r.Add(S(d - 2, 'l') + " = " + S(d - 2, 'l') + " << " + S(d - 1, 'i') + ";"); break;
                case 0x7b: r.Add(S(d - 2, 'l') + " = " + S(d - 2, 'l') + " >> " + S(d - 1, 'i') + ";"); break;
                case 0x7d: r.Add(S(d - 2, 'l') + " = (long)((ulong)" + S(d - 2, 'l') + " >> " + S(d - 1, 'i') + ");"); break;
                case 0x7e: Bin(r, d, "&", 'i'); break;
                case 0x7f: Bin(r, d, "&", 'l'); break;
                case 0x80: Bin(r, d, "|", 'i'); break;
                case 0x81: Bin(r, d, "|", 'l'); break;
                case 0x82: Bin(r, d, "^", 'i'); break;
                case 0x83: Bin(r, d, "^", 'l'); break;
                case 0x84: r.Add(L(ins.A, 'i') + " += " + ins.B + ";"); break;
                case 0x85: r.Add(S(d - 1, 'l') + " = (long)" + S(d - 1, 'i') + ";"); break;
                case 0x88: r.Add(S(d - 1, 'i') + " = (int)" + S(d - 1, 'l') + ";"); break;
                case 0x91: r.Add(S(d - 1, 'i') + " = (int)(sbyte)" + S(d - 1, 'i') + ";"); break;
                case 0x92: r.Add(S(d - 1, 'i') + " = (int)(char)" + S(d - 1, 'i') + ";"); break;
                case 0x93: r.Add(S(d - 1, 'i') + " = (int)(short)" + S(d - 1, 'i') + ";"); break;
                case 0x94:
                    r.Add(S(d - 2, 'i') + " = (" + S(d - 2, 'l') + " > " + S(d - 1, 'l') + " ? 1 : (" + S(d - 2, 'l') + " == " + S(d - 1, 'l') + " ? 0 : -1));");
                    break;
                case 0x99: case 0x9a: case 0x9b: case 0x9c: case 0x9d: case 0x9e:
                    r.Add("if (" + S(d - 1, 'i') + " " + IfOps[op - 0x99] + " 0) " + Jump(ins.A)); break;
                case 0x9f: case 0xa0: case 0xa1: case 0xa2: case 0xa3: case 0xa4:
                    r.Add("if (" + S(d - 2, 'i') + " " + IfOps[op - 0x9f] + " " + S(d - 1, 'i') + ") " + Jump(ins.A)); break;
                case 0xa5: r.Add("if (" + S(d - 2, 'a') + " == " + S(d - 1, 'a') + ") " + Jump(ins.A)); break;
                case 0xa6: r.Add("if (" + S(d - 2, 'a') + " != " + S(d - 1, 'a') + ") " + Jump(ins.A)); break;
                case 0xa7: r.Add(Jump(ins.A)); break;
                case 0xaa: case 0xab:
                    for (int k = 0; k < ins.Keys.Length; k++)
                        r.Add("if (" + S(d - 1, 'i') + " == " + ins.Keys[k] + ") " + Jump(ins.Targets[k]));
                    r.Add(Jump(ins.Default));
                    break;
                case 0xac: {
                    string rt = CsType(_ctx, _retType);
                    if (rt == "int") r.Add("return " + S(d - 1, 'i') + ";");
                    else r.Add("return (" + rt + ")(" + S(d - 1, 'i') + ");");
                    break;
                }
                case 0xad: r.Add("return " + S(d - 1, 'l') + ";"); break;
                case 0xb0: {
                    string rt = CsType(_ctx, _retType);
                    if (rt == "object") r.Add("return " + S(d - 1, 'a') + ";");
                    else r.Add("return (" + rt + ")(" + S(d - 1, 'a') + ");");
                    break;
                }
                case 0xb1: r.Add("return;"); break;
                case 0xb2: { // getstatic
                    _cf.MemberRef(ins.A, out o, out n, out desc);
                    char k = Kind(desc);
                    string fx = o + "." + FieldName(n, desc);
                    if (k == 'i') r.Add(S(d, 'i') + " = (int)(" + fx + ");");
                    else r.Add(S(d, k) + " = " + fx + ";");
                    break;
                }
                case 0xb3: { // putstatic
                    _cf.MemberRef(ins.A, out o, out n, out desc);
                    r.Add(o + "." + FieldName(n, desc) + " = " + StoreValue(desc, d - 1) + ";");
                    break;
                }
                case 0xb4: { // getfield
                    _cf.MemberRef(ins.A, out o, out n, out desc);
                    char k = Kind(desc);
                    string fx = "((" + o + ")" + S(d - 1, 'a') + ")." + FieldName(n, desc);
                    if (k == 'i') r.Add(S(d - 1, 'i') + " = (int)(" + fx + ");");
                    else r.Add(S(d - 1, k) + " = " + fx + ";");
                    break;
                }
                case 0xb5: { // putfield
                    _cf.MemberRef(ins.A, out o, out n, out desc);
                    r.Add("((" + o + ")" + S(d - 2, 'a') + ")." + FieldName(n, desc) + " = " + StoreValue(desc, d - 1) + ";");
                    break;
                }
                case 0xb6: case 0xb7: case 0xb8: case 0xb9:
                    Invoke(r, ins, d, st);
                    break;
                case 0xbb: {
                    string cn = _cf.ClassName(ins.A);
                    string t = _ctx.IsGameClass(cn) ? cn : ApiType(cn);
                    if (t == null) throw new NotSupportedException("new " + cn);
                    r.Add(S(d, 'a') + " = new " + t + "();");
                    break;
                }
                case 0xbc: {
                    string et;
                    switch (ins.A) {
                        case 4: case 8: et = "sbyte"; break;
                        case 5: case 10: et = "int"; break;
                        case 9: et = "short"; break;
                        case 11: et = "long"; break;
                        default: throw new NotSupportedException("newarray " + ins.A);
                    }
                    r.Add(S(d - 1, 'a') + " = new " + et + "[" + S(d - 1, 'i') + "];");
                    break;
                }
                case 0xbd: r.Add(S(d - 1, 'a') + " = new object[" + S(d - 1, 'i') + "];"); break;
                case 0xbe: r.Add(S(d - 1, 'i') + " = ((System.Array)" + S(d - 1, 'a') + ").Length;"); break;
                case 0xbf: r.Add("throw (System.Exception)" + S(d - 1, 'a') + ";"); break;
                case 0xc0: break;
                case 0xc1: r.Add(S(d - 1, 'i') + " = (" + S(d - 1, 'a') + " != null ? 1 : 0);"); break;
                case 0xc2: case 0xc3: break;
                case 0xc5: {
                    string at = _cf.ClassName(ins.A);
                    int dims = ins.B;
                    string elem = at.Substring(dims);
                    string et = (dims == at.Length - 1) ? CsType(_ctx, "[" + elem).Replace("[]", "") : "object";
                    if (at.Length - dims != 1) et = "object";
                    var ds = new List<string>();
                    for (int k = 0; k < dims; k++) ds.Add(S(d - dims + k, 'i'));
                    r.Add(S(d - dims, 'a') + " = JRuntime.MultiArray" + dims + "D<" + et + ">(" + string.Join(", ", ds) + ");");
                    break;
                }
                case 0xc6: r.Add("if (" + S(d - 1, 'a') + " == null) " + Jump(ins.A)); break;
                case 0xc7: r.Add("if (" + S(d - 1, 'a') + " != null) " + Jump(ins.A)); break;
                default: throw new NotSupportedException("opcode 0x" + op.ToString("X2"));
            }
            return r;
        }

        static void Bin(List<string> r, int d, string op, char k) {
            r.Add(S(d - 2, k) + " = " + S(d - 2, k) + " " + op + " " + S(d - 1, k) + ";");
        }

        string StoreValue(string desc, int slot) {
            char k = Kind(desc);
            if (k == 'l') return S(slot, 'l');
            string t = CsType(_ctx, desc);
            if (k == 'i') return t == "int" ? S(slot, 'i') : "(" + t + ")(" + S(slot, 'i') + ")";
            if (t == "object") return S(slot, 'a');
            return "(" + t + ")(" + S(slot, 'a') + ")";
        }

        string GameArg(string t, int slot) {
            char k = Kind(t);
            if (k == 'l') return S(slot, 'l');
            string ct = CsType(_ctx, t);
            if (k == 'i') return ct == "int" ? S(slot, 'i') : "(" + ct + ")(" + S(slot, 'i') + ")";
            if (ct == "object") return S(slot, 'a');
            return "(" + ct + ")(" + S(slot, 'a') + ")";
        }

        string ApiArg(string t, int slot) {
            char k = Kind(t);
            if (k == 'i') return S(slot, 'i');
            if (k == 'l') return S(slot, 'l');
            if (t[0] == '[') return "(" + CsType(_ctx, t) + ")" + S(slot, 'a');
            string cn = t.Substring(1, t.Length - 2);
            if (_ctx.IsGameClass(cn)) return "(" + cn + ")" + S(slot, 'a');
            string at = ApiType(cn);
            if (at == null) return S(slot, 'a');
            return "(" + at + ")" + S(slot, 'a');
        }

        void Invoke(List<string> r, Insn ins, int d, char[] st) {
            string o, n, desc, ret;
            _cf.MemberRef(ins.A, out o, out n, out desc);
            var args = ParseArgs(desc, out ret);
            bool isStatic = ins.Op == 0xb8;
            int argBase = d - args.Count;
            int recv = isStatic ? -1 : argBase - 1;
            char rk = Kind(ret);
            int resSlot = isStatic ? argBase : recv;

            if (_ctx.IsGameClass(o)) {
                var a = new List<string>();
                for (int i = 0; i < args.Count; i++) a.Add(GameArg(args[i], argBase + i));
                string target = isStatic ? o : "((" + o + ")" + S(recv, 'a') + ")";
                string call = target + "." + MethodName(n, desc) + "(" + string.Join(", ", a) + ")";
                r.Add(Result(rk, resSlot, call));
                return;
            }

            string key = o + "." + n + desc;
            string sp = Special(key, recv, argBase, args);
            if (sp != null) {
                if (sp.Length > 0) r.Add(rk == 'v' ? sp + ";" : Result(rk, resSlot, sp));
                return;
            }
            if (n == "<init>") {
                if (o == "java/lang/Object" || o == "javax/microedition/lcdui/Canvas" || o == "javax/microedition/midlet/MIDlet") return;
                string jt = ApiType(o);
                if (jt == null) throw new NotSupportedException("ctor " + key);
                var a = new List<string>();
                for (int i = 0; i < args.Count; i++) a.Add(ApiArg(args[i], argBase + i));
                r.Add("((" + jt + ")" + S(recv, 'a') + ").Init(" + string.Join(", ", a) + ");");
                return;
            }
            string t = ApiType(o);
            if (t == null) throw new NotSupportedException("api " + key);
            var aa = new List<string>();
            for (int i = 0; i < args.Count; i++) aa.Add(ApiArg(args[i], argBase + i));
            string tgt = isStatic ? t : "((" + t + ")" + S(recv, 'a') + ")";
            string c = tgt + "." + Pascal(n) + "(" + string.Join(", ", aa) + ")";
            r.Add(Result(rk, resSlot, c));
        }

        static string Result(char rk, int slot, string call) {
            if (rk == 'v') return call + ";";
            if (rk == 'i') return S(slot, 'i') + " = (int)(" + call + ");";
            return S(slot, rk) + " = " + call + ";";
        }

        // Returns null when not special, "" to emit nothing, otherwise the call expression.
        string Special(string key, int recv, int ab, List<string> args) {
            switch (key) {
                case "java/lang/Thread.yield()V": return "JRuntime.Yield()";
                case "java/lang/Thread.sleep(J)V": return "JRuntime.Sleep(" + S(ab, 'l') + ")";
                case "java/lang/System.currentTimeMillis()J": return "JRuntime.CurrentTimeMillis()";
                case "java/lang/System.gc()V": return "";
                case "java/lang/System.arraycopy(Ljava/lang/Object;ILjava/lang/Object;II)V":
                    return "System.Array.Copy((System.Array)" + S(ab, 'a') + ", " + S(ab + 1, 'i') + ", (System.Array)" + S(ab + 2, 'a') + ", " + S(ab + 3, 'i') + ", " + S(ab + 4, 'i') + ")";
                case "java/lang/String.valueOf(I)Ljava/lang/String;": return "(" + S(ab, 'i') + ").ToString()";
                case "java/lang/String.equals(Ljava/lang/Object;)Z": return "(object.Equals((string)" + S(recv, 'a') + ", " + S(ab, 'a') + ") ? 1 : 0)";
                case "java/lang/String.length()I": return "((string)" + S(recv, 'a') + ").Length";
                case "java/lang/String.charAt(I)C": return "(int)((string)" + S(recv, 'a') + ")[" + S(ab, 'i') + "]";
                case "java/lang/Object.getClass()Ljava/lang/Class;": return "JClass.Instance";
                case "java/lang/Class.getResourceAsStream(Ljava/lang/String;)Ljava/io/InputStream;": return "JRuntime.GetResourceAsStream((string)" + S(ab, 'a') + ")";
                case "java/lang/StringBuffer.toString()Ljava/lang/String;": return "((JStringBuffer)" + S(recv, 'a') + ").ToJString()";
                case "java/lang/StringBuffer.append(Ljava/lang/String;)Ljava/lang/StringBuffer;": return "((JStringBuffer)" + S(recv, 'a') + ").Append(" + S(ab, 'a') + ")";
            }
            return null;
        }
    }
}
}
