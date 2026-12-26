using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using VREAndroids;

namespace VREAndroidsRecharge
{
    public static class Batteries
    {
        // Below this level the android uses a battery from its inventory.
        public const float AutoUseBelow = 0.08f;

        public static bool IsBattery(ThingDef def)
        {
            return def != null && (def.defName == "VREAC_Battery" || def.defName == "VREAC_BatteryAdvanced");
        }

        // Regular first, advanced only if there are no regular ones.
        public static void Consume(Pawn pawn, Thing battery)
        {
            CompUseEffect_AndroidBattery effect = battery.TryGetComp<CompUseEffect_AndroidBattery>();
            if (effect == null)
            {
                return;
            }
            effect.DoEffect(pawn);
            battery.SplitOff(1).Destroy(DestroyMode.Vanish);
        }

        public static Thing InInventory(Pawn pawn)
        {
            if (pawn.inventory == null)
            {
                return null;
            }
            Thing advanced = null;
            foreach (Thing thing in pawn.inventory.innerContainer)
            {
                if (thing.def.defName == "VREAC_Battery")
                {
                    return thing;
                }
                if (thing.def.defName == "VREAC_BatteryAdvanced")
                {
                    advanced = thing;
                }
            }
            return advanced;
        }
    }

    // Automatic use: an order to use the battery, also while drafted.
    [HarmonyPatch(typeof(Hediff_AndroidReactor), "TickInterval")]
    public static class Battery_AutoUse_Patch
    {
        // After the main patch that recalculates the charge.
        [HarmonyPriority(Priority.Low)]
        public static void Postfix(Hediff_AndroidReactor __instance, int delta)
        {
            Pawn pawn = __instance.pawn;
            if (!pawn.IsHashIntervalTick(Hediff_AndroidReactor.AndroidReactorTickRate, delta)
                || __instance.Energy >= Batteries.AutoUseBelow
                || !pawn.IsAndroid() || !Recharge.IsOurs(pawn) || Recharge.IsCharging(pawn)
                || (pawn.Downed && __instance.Energy > 0f))
            {
                return;
            }
            Thing battery = Batteries.InInventory(pawn);
            if (battery == null)
            {
                return;
            }
            // Caravans have no jobs, so the battery is consumed immediately there.
            if (!pawn.Spawned)
            {
                if (pawn.MapHeld == null)
                {
                    Batteries.Consume(pawn, battery);
                }
                return;
            }
            JobDef def = DefDatabase<JobDef>.GetNamedSilentFail("VREAC_UseBattery");
            if (def == null || pawn.Downed || pawn.InMentalState || pawn.CurJobDef == def)
            {
                return;
            }
            pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(def, battery, pawn), null, false);
        }
    }

    public class JobDriver_UseBattery : JobDriver
    {
        private const int UseTicks = 120;

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            return true;
        }

        public override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOn(() => job.targetA.Thing == null || pawn.inventory == null
                || !pawn.inventory.innerContainer.Contains(job.targetA.Thing));
            Toil wait = Toils_General.Wait(UseTicks, TargetIndex.None);
            wait.WithProgressBarToilDelay(TargetIndex.B);
            yield return wait;
            yield return Toils_General.Do(delegate { Batteries.Consume(pawn, job.targetA.Thing); });
        }
    }

    // The android carries as many batteries as its drug policy specifies.
    public class JobGiver_StockBatteries : ThinkNode_JobGiver
    {
        private static readonly string[] Names = { "VREAC_Battery", "VREAC_BatteryAdvanced" };

        public override float GetPriority(Pawn pawn)
        {
            return pawn.IsAndroid() && Recharge.IsOurs(pawn) ? 9f : 0f;
        }

        public override Job TryGiveJob(Pawn pawn)
        {
            if (!pawn.IsAndroid() || !Recharge.IsOurs(pawn) || pawn.Map == null
                || pawn.inventory == null || pawn.drugs == null || pawn.drugs.CurrentPolicy == null)
            {
                return null;
            }
            foreach (string name in Names)
            {
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                if (def == null)
                {
                    continue;
                }
                int need = pawn.drugs.CurrentPolicy[def].takeToInventory
                    - pawn.inventory.innerContainer.TotalStackCountOfDef(def);
                if (need <= 0)
                {
                    continue;
                }
                Thing found = GenClosest.ClosestThingReachable(pawn.Position, pawn.Map, ThingRequest.ForDef(def),
                    PathEndMode.ClosestTouch, TraverseParms.For(pawn), 9999f,
                    t => !t.IsForbidden(pawn) && pawn.CanReserve(t));
                if (found == null)
                {
                    continue;
                }
                Job job = JobMaker.MakeJob(JobDefOf.TakeCountToInventory, found);
                job.count = Math.Min(need, found.stackCount);
                return job;
            }
            return null;
        }
    }

    // VRE Android replaces the drug policy button with a label for androids. Restore the button.
    [StaticConstructorOnStartup]
    public static class DrugPolicyButtonRestore
    {
        static DrugPolicyButtonRestore()
        {
            LongEventHandler.ExecuteWhenFinished(delegate
            {
                var original = AccessTools.Method(typeof(DrugPolicyUIUtility), "DoAssignDrugPolicyButtons");
                var prefix = AccessTools.Method("VREAndroids.DrugPolicyUIUtility_DoAssignDrugPolicyButtons_Patch:Prefix");
                if (original == null || prefix == null)
                {
                    Log.Warning("[VREAC] Could not restore the drug policy button for androids.");
                    return;
                }
                new Harmony("local.vreandroids.recharge").Unpatch(original, prefix);
            });
        }
    }

    // Batteries are never taken on a schedule (especially by non-androids).
    [HarmonyPatch(typeof(Pawn_DrugPolicyTracker), "ShouldTryToTakeScheduledNow")]
    public static class Battery_NoSchedule_Patch
    {
        public static void Postfix(ThingDef ingestible, ref bool __result)
        {
            if (Batteries.IsBattery(ingestible))
            {
                __result = false;
            }
        }
    }

    // A battery cannot be eaten or drunk, by humans or androids.
    [HarmonyPatch(typeof(JobDriver_Ingest), "TryMakePreToilReservations")]
    public static class Battery_NoIngest_Patch
    {
        public static bool Prefix(JobDriver_Ingest __instance, ref bool __result)
        {
            Thing thing = __instance.job.targetA.Thing;
            if (thing == null || !Batteries.IsBattery(thing.def))
            {
                return true;
            }
            __result = false;
            return false;
        }
    }

    // Remove the "administer drug" operations for batteries.
    [HarmonyPatch(typeof(RecipeDef), "AvailableOnNow")]
    public static class Battery_NoAdminister_Patch
    {
        public static void Postfix(RecipeDef __instance, ref bool __result)
        {
            if (__instance.defName.Contains("Administer_VREAC_Battery"))
            {
                __result = false;
            }
        }
    }
}
