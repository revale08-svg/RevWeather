using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace Revale.Weather
{
    /// <summary>
    /// Pure IL rewrite used by TerrainStencilTagHooks (no game state, unit-testable against the live VRage.Render11 IL):
    /// every MyRenderContext.SetDepthStencilState(IDepthStencilState,int) call becomes
    /// [Ldarg_0 [Ldarg_1]] Call helper, with the original instruction's labels / exception blocks moved onto the first emitted instruction.
    /// </summary>
    internal static class TerrainStencilIlRewriter
    {
        public static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> ins, MethodInfo helper, Type rcType, bool pushThis, bool pushArg1, out int replaced)
        {
            var list = new List<CodeInstruction>(ins);
            var outList = new List<CodeInstruction>(list.Count + 8);
            int count = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                MethodInfo mi = ci.operand as MethodInfo;
                bool hit = (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && mi != null
                    && mi.Name == "SetDepthStencilState" && mi.DeclaringType == rcType && mi.GetParameters().Length == 2;
                if (!hit)
                {
                    outList.Add(ci);
                    continue;
                }

                count++;
                if (pushThis)
                {
                    // The original instruction (and its labels / exception blocks) becomes the first inserted instruction.
                    ci.opcode = OpCodes.Ldarg_0;
                    ci.operand = null;
                    outList.Add(ci);
                    if (pushArg1)
                        outList.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    outList.Add(new CodeInstruction(OpCodes.Call, helper));
                }
                else
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    outList.Add(ci);
                }
            }
            replaced = count;
            return outList;
        }
    }
}
