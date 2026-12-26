using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using VREAndroids;

namespace VREAndroidsRecharge
{
    // ----- Medical stand: no owners -----

    [HarmonyPatch(typeof(CompAssignableToPawn_AndroidStand), "TryAssignPawn")]
    public static class MedicalStand_Assign_Patch
    {
        public static bool Prefix(CompAssignableToPawn_AndroidStand __instance)
        {
            Building_Bed bed = __instance.parent as Building_Bed;
            return bed == null || !bed.Medical;
        }
    }

    [HarmonyPatch(typeof(CompAssignableToPawn_AndroidStand), "ShouldShowAssignmentGizmo")]
    public static class MedicalStand_AssignGizmo_Patch
    {
        public static void Postfix(CompAssignableToPawn_AndroidStand __instance, ref bool __result)
        {
            Building_Bed bed = __instance.parent as Building_Bed;
            if (bed != null && bed.Medical)
            {
                __result = false;
            }
        }
    }

    // ----- Self repair (formerly self recharge) -----

    public static class SelfRepair
    {
        public static bool Allowed(Pawn pawn)
        {
            return !Recharge.Settings.selfRepairNeedsSubroutine || pawn.HasActiveGene(VREA_DefOf.VREA_SelfRecharge);
        }
    }

    // Both the crafter's work and the "patient" walking to bed go through this check.
    [HarmonyPatch(typeof(WorkGiver_RepairAndroid), "HasJobOn")]
    public static class SelfRepair_HasJob_Patch
    {
        public static void Postfix(ref bool __result, Pawn pawn, Thing t)
        {
            if (__result && pawn == t && !SelfRepair.Allowed(pawn))
            {
                __result = false;
            }
        }
    }

    // The self repair checkbox on the health tab cannot be enabled without the subroutine.
    [HarmonyPatch]
    public static class SelfRepair_Checkbox_Patch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(AccessTools.TypeByName("VREAndroids.HealthCardUtility_DrawOverviewTab_Patch"),
                "DrawOverviewTabAndroid", null, null);
        }

        public static void Postfix(Pawn pawn)
        {
            if (pawn.playerSettings != null && pawn.playerSettings.selfTend && !SelfRepair.Allowed(pawn))
            {
                pawn.playerSettings.selfTend = false;
                Messages.Message("VREAC.SelfRepairNeedsSubroutine".Translate(), MessageTypeDefOf.RejectInput, false);
            }
        }
    }

    // Repairing yourself takes longer than repairing someone else: both tending wounds and restoring.
    [HarmonyPatch(typeof(JobDriver_RepairAndroid), "MakeNewToils")]
    public static class SelfRepair_Speed_Patch
    {
        private const int TicksPerHeal = 200;
        private static readonly FieldInfo TicksToNextRepair = AccessTools.Field(typeof(JobDriver_RepairAndroid), "ticksToNextRepair");

        public static IEnumerable<Toil> Postfix(IEnumerable<Toil> __result, JobDriver_RepairAndroid __instance)
        {
            bool self = __instance.job.targetA.Thing == __instance.pawn;
            foreach (Toil toil in __result)
            {
                if (self && toil.defaultCompleteMode == ToilCompleteMode.Delay)
                {
                    SlowDown(toil, __instance, Math.Max(1f, Recharge.Settings.selfRepairSlowdown));
                }
                yield return toil;
            }
        }

        private static void SlowDown(Toil toil, JobDriver_RepairAndroid driver, float slowdown)
        {
            // Tending wounds has a finite duration, restoring lasts "forever".
            if (toil.defaultDuration < int.MaxValue / 4)
            {
                toil.defaultDuration = (int)(toil.defaultDuration * slowdown);
                return;
            }
            toil.AddPreInitAction(delegate
            {
                TicksToNextRepair.SetValue(driver, (int)(TicksPerHeal * slowdown));
            });
            Action<int> original = toil.tickIntervalAction;
            toil.tickIntervalAction = delegate(int delta)
            {
                int before = (int)TicksToNextRepair.GetValue(driver);
                original(delta);
                int after = (int)TicksToNextRepair.GetValue(driver);
                // The counter went up: the original has just repaired something and started a new countdown.
                if (after > before)
                {
                    TicksToNextRepair.SetValue(driver, (int)(after * slowdown));
                }
            };
        }
    }

    // Remove the old self recharge ability: replacing your own reactor.
    [HarmonyPatch(typeof(Reactor), "GetFloatMenuOptions")]
    public static class Reactor_FloatMenu_Patch
    {
        public static IEnumerable<FloatMenuOption> Postfix(IEnumerable<FloatMenuOption> __result)
        {
            string replace = "VREA.ReplaceReactor".Translate();
            foreach (FloatMenuOption option in __result)
            {
                if (option.Label != replace)
                {
                    yield return option;
                }
            }
        }
    }

    // ----- Disposable batteries -----

    public class CompProperties_AndroidBattery : CompProperties_UseEffect
    {
        public float charge = 0.25f;
        public HediffDef hediff;
        // A second effect with its own duration.
        public HediffDef bonusHediff;

        public CompProperties_AndroidBattery()
        {
            compClass = typeof(CompUseEffect_AndroidBattery);
        }
    }

    public class CompUseEffect_AndroidBattery : CompUseEffect
    {
        private CompProperties_AndroidBattery BatteryProps
        {
            get { return (CompProperties_AndroidBattery)props; }
        }

        public override AcceptanceReport CanBeUsedBy(Pawn p)
        {
            Hediff_AndroidReactor reactor = p.IsAndroid() ? Recharge.Reactor(p) : null;
            if (reactor == null)
            {
                return "VREAC.OnlyAndroids".Translate();
            }
            // A battery with an effect can be used even at full charge.
            if (BatteryProps.hediff == null && reactor.Energy >= 0.99f)
            {
                return "VREAC.FullyCharged".Translate();
            }
            return true;
        }

        // Using it again resets the duration; the effect does not stack.
        private static void Refresh(Pawn pawn, HediffDef def)
        {
            if (def == null)
            {
                return;
            }
            Hediff old = pawn.health.hediffSet.GetFirstHediffOfDef(def, false);
            if (old != null)
            {
                pawn.health.RemoveHediff(old);
            }
            pawn.health.AddHediff(HediffMaker.MakeHediff(def, pawn, null));
        }

        public override void DoEffect(Pawn usedBy)
        {
            base.DoEffect(usedBy);
            Hediff_AndroidReactor reactor = Recharge.Reactor(usedBy);
            if (reactor == null)
            {
                return;
            }
            reactor.Energy = reactor.Energy + BatteryProps.charge;
            Refresh(usedBy, BatteryProps.hediff);
            Refresh(usedBy, BatteryProps.bonusHediff);
        }
    }
}
