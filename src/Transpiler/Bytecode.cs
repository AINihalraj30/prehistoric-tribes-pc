// JVM bytecode decoder for the Prehistoric Tribes PC transpiler.
// Original code for the Prehistoric Tribes PC project (MIT).
using System;
using System.Collections.Generic;

namespace PtPort.Transpiler {

public sealed class Insn {
    public int Pc;
    public int Op;
    public int Len;
    public int A;            // local index / cp index / immediate / branch target / atype
    public int B;            // iinc const / multianewarray dims
    public int[] Keys;       // switch keys
    public int[] Targets;    // switch targets
    public int Default;      // switch default target
    public override string ToString() { return Pc + ": " + Op.ToString("X2"); }
}

public static class Bytecode {
    static int S1(byte[] c, int p) { return (sbyte)c[p]; }
    static int U1(byte[] c, int p) { return c[p]; }
    static int S2(byte[] c, int p) { return (short)((c[p] << 8) | c[p + 1]); }
    static int U2(byte[] c, int p) { return (c[p] << 8) | c[p + 1]; }
    static int S4(byte[] c, int p) { return (c[p] << 24) | (c[p + 1] << 16) | (c[p + 2] << 8) | c[p + 3]; }

    public static List<Insn> Decode(byte[] code) {
        var list = new List<Insn>();
        int pc = 0;
        while (pc < code.Length) {
            var i = new Insn { Pc = pc, Op = code[pc] };
            int op = i.Op;
            int len;
            if (op == 0x10) { i.A = S1(code, pc + 1); len = 2; }                       // bipush
            else if (op == 0x11) { i.A = S2(code, pc + 1); len = 3; }                  // sipush
            else if (op == 0x12) { i.A = U1(code, pc + 1); len = 2; }                  // ldc
            else if (op == 0x13 || op == 0x14) { i.A = U2(code, pc + 1); len = 3; }    // ldc_w, ldc2_w
            else if (op >= 0x15 && op <= 0x19) { i.A = U1(code, pc + 1); len = 2; }    // xload
            else if (op >= 0x36 && op <= 0x3a) { i.A = U1(code, pc + 1); len = 2; }    // xstore
            else if (op == 0x84) { i.A = U1(code, pc + 1); i.B = S1(code, pc + 2); len = 3; } // iinc
            else if ((op >= 0x99 && op <= 0xa8) || op == 0xc6 || op == 0xc7) { i.A = pc + S2(code, pc + 1); len = 3; }
            else if (op == 0xa9) { i.A = U1(code, pc + 1); len = 2; }                  // ret
            else if (op == 0xaa) {                                                     // tableswitch
                int p = (pc + 4) & ~3;
                i.Default = pc + S4(code, p);
                int lo = S4(code, p + 4), hi = S4(code, p + 8);
                int n = hi - lo + 1;
                i.Keys = new int[n]; i.Targets = new int[n];
                for (int k = 0; k < n; k++) { i.Keys[k] = lo + k; i.Targets[k] = pc + S4(code, p + 12 + 4 * k); }
                len = p + 12 + 4 * n - pc;
            } else if (op == 0xab) {                                                   // lookupswitch
                int p = (pc + 4) & ~3;
                i.Default = pc + S4(code, p);
                int n = S4(code, p + 4);
                i.Keys = new int[n]; i.Targets = new int[n];
                for (int k = 0; k < n; k++) { i.Keys[k] = S4(code, p + 8 + 8 * k); i.Targets[k] = pc + S4(code, p + 12 + 8 * k); }
                len = p + 8 + 8 * n - pc;
            }
            else if (op >= 0xb2 && op <= 0xb8) { i.A = U2(code, pc + 1); len = 3; }    // field/method
            else if (op == 0xb9) { i.A = U2(code, pc + 1); len = 5; }                  // invokeinterface
            else if (op == 0xbb || op == 0xbd || op == 0xc0 || op == 0xc1) { i.A = U2(code, pc + 1); len = 3; }
            else if (op == 0xbc) { i.A = U1(code, pc + 1); len = 2; }                  // newarray
            else if (op == 0xc5) { i.A = U2(code, pc + 1); i.B = U1(code, pc + 3); len = 4; }
            else if (op == 0xc4) {                                                     // wide
                int wop = code[pc + 1];
                i.Op = wop; i.A = U2(code, pc + 2);
                if (wop == 0x84) { i.B = S2(code, pc + 4); len = 6; } else len = 4;
            }
            else if (op == 0xc8 || op == 0xc9) { i.A = pc + S4(code, pc + 1); i.Op = op == 0xc8 ? 0xa7 : 0xa8; len = 5; }
            else len = 1;
            i.Len = len;
            list.Add(i);
            pc += len;
        }
        return list;
    }
}
}
