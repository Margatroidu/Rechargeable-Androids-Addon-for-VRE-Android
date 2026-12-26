using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using VREAndroids;

namespace VREAndroidsRecharge
{
    // Batteries count as drugs so that drug policies work, which makes the game draw
    // an "eat" button for them on any pawn. Remove them from the inventory drug list.
    [HarmonyPatch(typeof(Pawn_InventoryTracker), "GetDrugs")]
    public static class Battery_HideFromDrugs_Patch
    {
        public static IEnumerable<Thing> Postfix(IEnumerable<Thing> __result)
        {
            foreach (Thing thing in __result)
            {
                if (!Batteries.IsBattery(thing.def))
                {
                    yield return thing;
                }
            }
        }
    }

    // The game runs this check before showing the "eat" button on the gear tab.
    [HarmonyPatch(typeof(FoodUtility), "WillIngestFromInventoryNow")]
    public static class Battery_NoEatButton_Patch
    {
        public static void Postfix(Thing inv, ref bool __result)
        {
            if (inv != null && Batteries.IsBattery(inv.def))
            {
                __result = false;
            }
        }
    }

    // Our own battery button: only for our androids while drafted.
    [HarmonyPatch(typeof(Pawn_InventoryTracker), "GetGizmos")]
    public static class Battery_Gizmo_Patch
    {
        public static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result, Pawn_InventoryTracker __instance)
        {
            foreach (Gizmo gizmo in __result)
            {
                yield return gizmo;
            }
            Pawn pawn = __instance.pawn;
            if (!pawn.Drafted || pawn.Downed || !pawn.IsAndroid() || !Recharge.IsOurs(pawn))
            {
                yield break;
            }
            Hediff_AndroidReactor reactor = Recharge.Reactor(pawn);
            if (reactor == null)
            {
                yield break;
            }
            // One button for each battery type in the inventory.
            List<ThingDef> shown = new List<ThingDef>();
            foreach (Thing thing in __instance.innerContainer)
            {
                if (!Batteries.IsBattery(thing.def) || shown.Contains(thing.def))
                {
                    continue;
                }
                shown.Add(thing.def);
                Thing battery = thing;
                Command_Action command = new Command_Action();
                command.defaultLabel = battery.def.LabelCap + " (" + __instance.innerContainer.TotalStackCountOfDef(battery.def) + ")";
                command.defaultDesc = battery.def.description;
                command.icon = battery.def.uiIcon;
                command.action = delegate
                {
                    JobDef job = DefDatabase<JobDef>.GetNamedSilentFail("VREAC_UseBattery");
                    pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(job, battery, pawn), JobTag.Misc, false);
                };
                CompUseEffect_AndroidBattery effect = battery.TryGetComp<CompUseEffect_AndroidBattery>();
                if (effect != null)
                {
                    AcceptanceReport report = effect.CanBeUsedBy(pawn);
                    if (!report.Accepted)
                    {
                        command.Disable(report.Reason);
                    }
                }
                yield return command;
            }
        }
    }
}
