// Applies the Prehistoric Tribes PC Remaster hooks and bugfixes onto the
// freshly transpiled C# output produced by JarTranspiler.
// Original code for the Prehistoric Tribes PC project (MIT).
using System;

namespace PtPort.Transpiler {

public static class GamePatcher {
    public static string Apply(string source) {
        if (string.IsNullOrEmpty(source)) throw new ArgumentException("source is empty");
        string s = source.Replace("\r\n", "\n");

        // 1. Add PC Remaster fields to class f
        s = ReplaceExact(s, "f_menuHitFields",
            "    public int f_S__I;\n" +
            "    public int f_T__I;\n" +
            "    public int[] f_a__Arr_I;",
            "    public int f_S__I;\n" +
            "    public int _menuHitQ = -1;\n" +
            "    public int _menuHitCount = 0;\n" +
            "    public int _menuHitTopY = 0;\n" +
            "    public int _menuHitRowH = 0;\n" +
            "    public int _menuHitCenterX = 120;\n" +
            "    public int _menuHitSeq = 0;\n" +
            "    public int f_T__I;\n" +
            "    public int[] f_a__Arr_I;");

        s = ReplaceExact(s, "f_remasterStaticFlags",
            "    public int f_ag__Z;\n" +
            "    public void m__init___Ltribes__V(tribes a_0) {",
            "    public int f_ag__Z;\n" +
            "    public static bool SuppressClassicHandSprite = false;\n" +
            "    public static sbyte PendingPlacementBuildingType = -1;\n" +
            "    public void m__init___Ltribes__V(tribes a_0) {");

        // 2. Class b hooks & bugfixes
        s = ReplaceExact(s, "b.m_b____V.callToArmsAndTraining",
            "        L_0: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s1_i = 1;\n" +
            "        ((b)s0_a).f_v__I = s1_i;\n" +
            "        L_5: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_i = (int)(((b)s0_a).f_v__I);\n" +
            "        s1_i = 50;\n" +
            "        if (s0_i > s1_i) goto L_251;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((b)s0_a).f_a__Lf_;",
            "        L_0: ;\n" +
            "        if (((b)l0_a).f_a__Lf_ != null && ((b)l0_a).f_a__Lf_.f_N__Z != 0) ArmyVisuals.CaptureAllCallToArmsWorkSnapshots(((b)l0_a).f_a__Lf_);\n" +
            "        s0_a = l0_a;\n" +
            "        s1_i = 1;\n" +
            "        ((b)s0_a).f_v__I = s1_i;\n" +
            "        L_5: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_i = (int)(((b)s0_a).f_v__I);\n" +
            "        s1_i = 50;\n" +
            "        if (s0_i > s1_i) goto L_251;\n" +
            "        if (ArmyVisuals.IsUnitInTraining(((b)l0_a).f_a__Lf_, ((b)l0_a).f_v__I)) goto L_238;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((b)s0_a).f_a__Lf_;");

        s = ReplaceExact(s, "b.m_b___I_Z.insideState80",
            "        s1_i = 85;\n" +
            "        if (s0_i != s1_i) goto L_143;\n" +
            "        L_109: ;",
            "        s1_i = 85;\n" +
            "        if (s0_i == s1_i) goto L_109;\n" +
            "        s1_i = 80;\n" +
            "        if (s0_i != s1_i) goto L_143;\n" +
            "        L_109: ;");

        s = ReplaceExact(s, "b.m_j____Z.updateM_A",
            "        ((b)s0_a).f_f__Z = s1_i;\n" +
            "        L_449: ;\n" +
            "        s0_a = l0_a;",
            "        ((b)s0_a).f_f__Z = s1_i;\n" +
            "        ((b)l0_a).m_A____V();\n" +
            "        L_449: ;\n" +
            "        s0_a = l0_a;");

        s = ReplaceExact(s, "b.m_a___BBBB_Z.hpCapReturn",
            "        s2_i = s2_i + s3_i;\n" +
            "        s2_i = (int)(sbyte)s2_i;\n" +
            "        ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "        s0_i = 1;\n" +
            "        return s0_i;",
            "        s2_i = s2_i + s3_i;\n" +
            "        s2_i = (int)(sbyte)s2_i;\n" +
            "        ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "        s0_i = (int)(((((b)l0_a).f_a__Arr_B[6767 + ((b)l0_a).f_v__I] & 0xFF) >= l3_i || (((b)l0_a).f_a__Arr_B[6767 + ((b)l0_a).f_v__I] & 0xFF) >= (int)(((b)l0_a).f_b__Arr_B[((b)l0_a).f_a__Arr_S[98] + (((b)l0_a).f_a__Arr_B[1414 + ((b)l0_a).f_v__I] & 0xFF)] & 0xFF)) ? 1 : 0);\n" +
            "        return s0_i;");

        s = ReplaceExact(s, "b.m_m____Z.skipTraining",
            "        return s0_i;\n" +
            "        L_186: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((b)s0_a).f_a__Arr_B;",
            "        return s0_i;\n" +
            "        L_186: ;\n" +
            "        if (ArmyVisuals.IsUnitInTraining(((b)l0_a).f_a__Lf_, ((b)l0_a).f_v__I)) return 0;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((b)s0_a).f_a__Arr_B;");

        s = ReplaceExact(s, "b.m_g____V.negCheck",
            "                case 704: _pc = 704;\n" +
            "                    goto case 705;\n" +
            "                case 705: _pc = 705;",
            "                case 704: _pc = 704;\n" +
            "                    if (s0_i < 0) goto case 743;\n" +
            "                    goto case 705;\n" +
            "                case 705: _pc = 705;");

        s = ReplaceExact(s, "b.m_g____V.boundsGuard",
            "                case 742: _pc = 742;\n" +
            "                    ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "                    goto case 743;",
            "                case 742: _pc = 742;\n" +
            "                    if (s0_a != null && s1_i >= 0 && s1_i < ((sbyte[])s0_a).Length) {\n" +
            "                        ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "                    }\n" +
            "                    goto case 743;");

        // 3. Class f occupant loop guard
        s = ReplaceExact(s, "f.m_a___IB_V.occGuard",
            "        l12_i = s0_i;\n" +
            "        L_289: ;\n" +
            "        s0_i = l12_i;\n" +
            "        if (s0_i <= 0) goto L_329;\n" +
            "        s0_a = l0_a;",
            "        l12_i = s0_i;\n" +
            "        int _occGuard = 0;\n" +
            "        L_289: ;\n" +
            "        s0_i = l12_i;\n" +
            "        if (s0_i <= 0 || s0_i > 100 || ++_occGuard > 20) goto L_329;\n" +
            "        s0_a = l0_a;");

        s = ReplaceExact(s, "f.m_a___IB_V.occBounds",
            "        s2_i = l12_i;\n" +
            "        s2_i = (int)(sbyte)s2_i;\n" +
            "        ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "        s0_a = l0_a;",
            "        s2_i = l12_i;\n" +
            "        s2_i = (int)(sbyte)s2_i;\n" +
            "        if (s1_i >= 0 && s1_i < ((sbyte[])s0_a).Length) ((sbyte[])s0_a)[s1_i] = (sbyte)s2_i;\n" +
            "        s0_a = l0_a;");

        // 4. Class f ArmyVisuals sprite & HUD hooks
        s = ReplaceExact(s, "f.m_p____V.beginDraw",
            "        L_0: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s1_a = l0_a;\n" +
            "        s1_a = ((f)s1_a).f_b__Arr_Arr_S;\n" +
            "        s2_i = 8;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_a = l0_a;\n" +
            "        s2_i = (int)(((f)s2_a).f_au__I);",
            "        L_0: ;\n" +
            "        ArmyVisuals.BeginUnitSpriteDraw((f)l0_a);\n" +
            "        s0_a = l0_a;\n" +
            "        s1_a = l0_a;\n" +
            "        s1_a = ((f)s1_a).f_b__Arr_Arr_S;\n" +
            "        s2_i = 8;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_a = l0_a;\n" +
            "        s2_i = (int)(((f)s2_a).f_au__I);");

        s = ReplaceExact(s, "f.m_p____V.endDraw",
            "        L_473: ;\n" +
            "        return;\n" +
            "    }",
            "        L_473: ;\n" +
            "        ArmyVisuals.EndUnitSpriteDraw();\n" +
            "        return;\n" +
            "    }");

        s = ReplaceExact(s, "f.m_q____V.healthBar",
            "        if (s0_i != s1_i) goto L_1590;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((f)s0_a).f_a__Lc_;",
            "        if (s0_i != s1_i) goto L_1590;\n" +
            "        ArmyVisuals.DrawEnemyOrAnimalHealthBar((f)l0_a);\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((f)s0_a).f_a__Lc_;");

        s = ReplaceExact(s, "f.m_q____V.armyGear",
            "        if (s0_i <= s1_i) goto L_1590;\n" +
            "        s0_i = 0;\n" +
            "        l1_i = s0_i;",
            "        if (s0_i <= s1_i) goto L_1590;\n" +
            "        ArmyVisuals.DrawUnitArmyGearAndTraining((f)l0_a);\n" +
            "        s0_i = 0;\n" +
            "        l1_i = s0_i;");

        s = ReplaceExact(s, "f.m_q____V.skipTrainCombat",
            "        if (s0_i > s1_i) goto L_1003;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_i = (int)(((f)s0_a).f_X__B);",
            "        if (s0_i > s1_i) goto L_1003;\n" +
            "        if (ArmyVisuals.IsUnitInTraining((f)l0_a, (int)(((f)l0_a).f_aq__I))) goto L_1003;\n" +
            "        if (ArmyVisuals.IsUnitInCombat((f)l0_a, (int)(((f)l0_a).f_aq__I))) goto L_1003;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_i = (int)(((f)s0_a).f_X__B);");

        s = ReplaceExact(s, "f.m_q____V.skillClamp1",
            "        s3_i = (int)(((sbyte[])s3_a)[s4_i]);\n" +
            "        if (s2_i <= s3_i) goto L_1153;\n" +
            "        s2_a = l0_a;",
            "        s3_i = (int)(((sbyte[])s3_a)[s4_i]);\n" +
            "        if (s2_i < s3_i) goto L_1153;\n" +
            "        s2_a = l0_a;");

        s = ReplaceExact(s, "f.m_q____V.skillClamp2",
            "        L_1276: ;\n" +
            "        s1_i = s1_i + s2_i;\n" +
            "        s2_i = 5;",
            "        L_1276: ;\n" +
            "        if (s2_i < 5) s2_i = 5;\n" +
            "        else if (s2_i > 9) s2_i = 9;\n" +
            "        s1_i = s1_i + s2_i;\n" +
            "        s2_i = 5;");

        // 5. Army clothes spritesheet swap in f.m_b___III_V
        s = ReplaceExact(s, "f.m_b___III_V.origSheet",
            "        l4_i = s0_i;\n" +
            "        l2_i += 11;\n" +
            "        l3_i += 8;",
            "        l4_i = s0_i;\n" +
            "        int origSheet_i = l4_i;\n" +
            "        l2_i += 11;\n" +
            "        l3_i += 8;");

        s = ReplaceExact(s, "f.m_b___III_V.sheet1",
            "        s2_i = 1;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_i = l4_i;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_a = l0_a;\n" +
            "        s2_a = ((f)s2_a).f_j__Arr_Arr_B;",
            "        s2_i = 1;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_i = l4_i;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        if (origSheet_i == 5 && ArmyVisuals.ActiveArmyClothesTier > 0) {\n" +
            "            JImage armySheet = ArmyVisuals.GetArmyClothesImage(ArmyVisuals.ActiveArmyClothesTier);\n" +
            "            if (armySheet != null) s1_a = armySheet;\n" +
            "        }\n" +
            "        s2_a = l0_a;\n" +
            "        s2_a = ((f)s2_a).f_j__Arr_Arr_B;");

        s = ReplaceExact(s, "f.m_b___III_V.sheet0",
            "        s2_i = 0;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_i = l4_i;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_a = l0_a;\n" +
            "        s2_a = ((f)s2_a).f_j__Arr_Arr_B;",
            "        s2_i = 0;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        s2_i = l4_i;\n" +
            "        s1_a = ((object[])s1_a)[s2_i];\n" +
            "        if (origSheet_i == 5 && ArmyVisuals.ActiveArmyClothesTier > 0) {\n" +
            "            JImage armySheet = ArmyVisuals.GetArmyClothesImage(ArmyVisuals.ActiveArmyClothesTier);\n" +
            "            if (armySheet != null) s1_a = armySheet;\n" +
            "        }\n" +
            "        s2_a = l0_a;\n" +
            "        s2_a = ((f)s2_a).f_j__Arr_Arr_B;");

        // 6. Division-by-zero & array-bounds guards in f.m_u____V
        s = ReplaceExact(s, "f.m_u____V.divAndBounds",
            "                case 1277: _pc = 1277;\n" +
            "                    s2_i = s2_i / s3_i;\n" +
            "                    goto case 1278;\n" +
            "                case 1278: _pc = 1278;\n" +
            "                    s1_i = ((int[])s1_a)[s2_i];",
            "                case 1277: _pc = 1277;\n" +
            "                    if (s3_i <= 0) s3_i = 1;\n" +
            "                    s2_i = s2_i / s3_i;\n" +
            "                    goto case 1278;\n" +
            "                case 1278: _pc = 1278;\n" +
            "                    if (s1_a != null && ((int[])s1_a).Length > 0) {\n" +
            "                        if (s2_i < 0) s2_i = 0;\n" +
            "                        if (s2_i >= ((int[])s1_a).Length) s2_i = ((int[])s1_a).Length - 1;\n" +
            "                    }\n" +
            "                    s1_i = ((int[])s1_a)[s2_i];");

        // 7. SuppressClassicHandSprite guards (13 call sites)
        s = WrapHand(s, "hand.q",
            "        s3_i = s3_i - s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.1",
            "        s2_i = l2_i;\n        s3_i = l3_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.2",
            "        s2_i = s2_i + s3_i;\n        s3_i = l3_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.3",
            "        s2_i = l2_i;\n        s3_i = l3_i;\n        s4_i = l5_i;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.4",
            "        s2_i = s2_i + s3_i;\n        s3_i = l3_i;\n        s4_i = l5_i;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.5",
            "        s3_i = s3_i * s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.6",
            "        L_593: ;\n        s0_a = l0_a;\n        s1_i = l3_i;\n        s2_i = l1_i;\n        s3_i = l2_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.7",
            "        s1_i = s1_i + s2_i;\n        s2_i = l1_i;\n        s3_i = l2_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.w.8",
            "        if (s0_i == s1_i) goto L_966;\n        s0_a = l0_a;\n        s1_i = l3_i;\n        s2_i = l1_i;\n        s3_i = l2_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.ibi.1",
            "        s2_i = s2_i - s3_i;\n        s3_i = l3_i;\n        s4_i = 8;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.ibi.2",
            "        s2_i = s2_i + s3_i;\n        s3_i = l3_i;\n        s4_i = 8;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.iii.1",
            "        s2_i = s2_i - s3_i;\n        s3_i = l7_i;\n        s4_i = 4;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");
        s = WrapHand(s, "hand.iii.2",
            "        s2_i = s2_i + s3_i;\n        s3_i = l7_i;\n        s4_i = 4;\n        s3_i = s3_i + s4_i;\n        s4_a = l0_a;\n        s4_i = (int)(((f)s4_a).f_e__I);");

        // 8. Menu hit-testing capture in f.m_c___III_V
        s = ReplaceExact(s, "f.m_c___III_V.menuHit",
            "        l5_i = s0_i;\n" +
            "        s0_i = 0;\n" +
            "        l8_i = s0_i;",
            "        l5_i = s0_i;\n" +
            "        ((f)l0_a)._menuHitQ = (int)((f)l0_a).f_Q__B;\n" +
            "        ((f)l0_a)._menuHitCount = ((f)l0_a).f_ab__I;\n" +
            "        ((f)l0_a)._menuHitTopY = l5_i + (int)((f)l0_a).f_b__S - 8;\n" +
            "        ((f)l0_a)._menuHitRowH = l6_i;\n" +
            "        ((f)l0_a)._menuHitCenterX = l4_i + (int)((f)l0_a).f_a__S - 11;\n" +
            "        ((f)l0_a)._menuHitSeq++;\n" +
            "        s0_i = 0;\n" +
            "        l8_i = s0_i;");

        // 9. Building placement & slot fixes in f.m_a___BIIIIZI_B
        s = ReplaceExact(s, "f.m_a___BIIIIZI_B.l7Guard",
            "                    l10_i = s0_i;\n" +
            "                    goto case 53;\n" +
            "                case 53: _pc = 53;",
            "                    l10_i = s0_i;\n" +
            "                    if (l7_i != -1) goto case 158;\n" +
            "                    goto case 53;\n" +
            "                case 53: _pc = 53;");

        s = ReplaceExact(s, "f.m_a___BIIIIZI_B.clearBldSlot",
            "                    ((f)s0_a).m_a___BBBB_V((sbyte)(s1_i), (sbyte)(s2_i), (sbyte)(s3_i), (sbyte)(s4_i));\n" +
            "                    goto case 725;\n" +
            "                case 725: _pc = 725;\n" +
            "                    s0_a = l0_a;\n" +
            "                    goto case 726;",
            "                    ((f)s0_a).m_a___BBBB_V((sbyte)(s1_i), (sbyte)(s2_i), (sbyte)(s3_i), (sbyte)(s4_i));\n" +
            "                    goto case 725;\n" +
            "                case 725: _pc = 725;\n" +
            "                    if (l10_i >= 1 && l10_i < 61 && ((f)l0_a).f_e__Arr_B != null) {\n" +
            "                        if (8749 + l10_i < ((f)l0_a).f_e__Arr_B.Length) ((f)l0_a).f_e__Arr_B[8749 + l10_i] = 0;\n" +
            "                        if (8566 + l10_i < ((f)l0_a).f_e__Arr_B.Length) ((f)l0_a).f_e__Arr_B[8566 + l10_i] = 0;\n" +
            "                    }\n" +
            "                    s0_a = l0_a;\n" +
            "                    goto case 726;");

        s = ReplaceExact(s, "f.m_a___BIIIIZI_B.pendingPlace",
            "                    s2_i = (int)(sbyte)s2_i;\n" +
            "                    goto case 773;\n" +
            "                case 773: _pc = 773;",
            "                    s2_i = (int)(sbyte)s2_i;\n" +
            "                    if (l1_i == 0 && f.PendingPlacementBuildingType >= 0 && f.PendingPlacementBuildingType < 12) {\n" +
            "                        s2_i = (int)f.PendingPlacementBuildingType;\n" +
            "                        f.PendingPlacementBuildingType = -1;\n" +
            "                    }\n" +
            "                    if (s2_i < 0 || s2_i >= 12) {\n" +
            "                        goto case 725;\n" +
            "                    }\n" +
            "                    goto case 773;\n" +
            "                case 773: _pc = 773;");

        // 10. Remove restrictive dotted shroud (state 1) while keeping unexplored black Fog of War (state 2)
        s = ReplaceExact(s, "f.m_a___II_B.fogShroud",
            "        L_24: ;\n" +
            "        s0_a = l0_a;\n" +
            "        s0_a = ((f)s0_a).f_a__Arr_Arr_Arr_I;\n" +
            "        s1_i = 1;\n" +
            "        s0_a = ((object[])s0_a)[s1_i];\n" +
            "        s1_i = l1_i;\n" +
            "        s2_i = 5;\n" +
            "        s1_i = s1_i >> s2_i;\n" +
            "        s0_a = ((object[])s0_a)[s1_i];\n" +
            "        s1_i = l2_i;\n" +
            "        s0_i = ((int[])s0_a)[s1_i];\n" +
            "        s1_i = l1_i;\n" +
            "        s0_i = s0_i >> s1_i;\n" +
            "        s1_i = 31;\n" +
            "        s0_i = s0_i & s1_i;\n" +
            "        s1_i = 1;\n" +
            "        s0_i = s0_i & s1_i;\n" +
            "        if (s0_i != 0) goto L_48;\n" +
            "        s0_i = 1;\n" +
            "        return (sbyte)(s0_i);\n" +
            "        L_48: ;\n" +
            "        s0_i = 0;\n" +
            "        return (sbyte)(s0_i);",
            "        L_24: ;\n" +
            "        // PC Remaster: remove restrictive dotted shroud (state 1) while keeping unexplored\n" +
            "        // solid black Fog of War (state 2) intact so explored areas stay bright & interactable.\n" +
            "        return (sbyte)0;");

        // 11. Post-load state sanitization in f.m_d___I_Z
        s = ReplaceExact(s, "f.m_d___I_Z.sanitize",
            "                    ((f)s0_a).f_L__B = (sbyte)(s1_i);\n" +
            "                    goto case 1991;\n" +
            "                case 1991: _pc = 1991;",
            "                    ((f)s0_a).f_L__B = (sbyte)(s1_i);\n" +
            "                    SaveSlotManager.SanitizeLoadedState((f)l0_a);\n" +
            "                    goto case 1991;\n" +
            "                case 1991: _pc = 1991;");

        return s.Replace("\n", "\r\n");
    }

    static string WrapHand(string s, string tag, string prefix) {
        const string call = "\n        ((f)s0_a).m_d___IIII_V(s1_i, s2_i, s3_i, s4_i);";
        const string wrapped =
            "\n        if (!(f.SuppressClassicHandSprite && (s1_i == 32 || s1_i == 37))) {\n" +
            "            ((f)s0_a).m_d___IIII_V(s1_i, s2_i, s3_i, s4_i);\n" +
            "        }";
        return ReplaceExact(s, tag, prefix + call, prefix + wrapped);
    }

    static string ReplaceExact(string s, string name, string target, string replacement) {
        int first = s.IndexOf(target, StringComparison.Ordinal);
        if (first < 0) {
            throw new InvalidOperationException("GamePatcher anchor not found: " + name);
        }
        int second = s.IndexOf(target, first + target.Length, StringComparison.Ordinal);
        if (second >= 0) {
            throw new InvalidOperationException("GamePatcher anchor matched multiple times: " + name);
        }
        return s.Substring(0, first) + replacement + s.Substring(first + target.Length);
    }
}
}
