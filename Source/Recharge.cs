using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using VREAndroids;

namespace VREAndroidsRecharge
{
    public class RechargeSettingsDef : Def
    {
        public float daysPerCharge = 3f;
        public float hoursToCharge = 6f;
        public float fastChargeSpeed = 2f;
        public float slowChargeSpeed = 0.5f;
        public float selfRepairSlowdown = 1.111f;
        public float selfRepairDrain = 5f;
        public bool selfRepairNeedsSubroutine = true;
        public float autoChargeAt = 0.1f;
        public float alertBelow = 0.05f;
        public float chargingPower = 500f;
        public float idlePower = 40f;
        public float wasteEveryDays = 15f;
        public bool useGeneEfficiency = true;
        public bool fastDrainOffMap = true;
        public float transferEfficiency = 0.7f;
        public float transferDonorReserve = 0.2f;
        public float transferHours = 4f;
        public float bioNutritionPerCharge = 5f;
        public float bioEatAt = 0.3f;
    }

    // Toggles of a particular stand. Saved together with it.
    public class StandOptions
    {
        private static readonly ConditionalWeakTable<Building_Bed, StandOptions> table = new ConditionalWeakTable<Building_Bed, StandOptions>();

        public bool allowCharging = true;
        public bool allowMemory = true;

        // Charging effect, not saved.
        public Mote chargeMote;
        public Pawn chargeMotePawn;

        public static StandOptions For(Building_Bed stand)
        {
            return table.GetOrCreateValue(stand);
        }
    }

    public class WasteTimer
    {
        private static readonly ConditionalWeakTable<Hediff_AndroidReactor, WasteTimer> table = new ConditionalWeakTable<Hediff_AndroidReactor, WasteTimer>();

        public int ticks;

        public static WasteTimer For(Hediff_AndroidReactor reactor)
        {
            return table.GetOrCreateValue(reactor);
        }
    }

    public static class Recharge
    {
        // Reactor lifetime in the original mod: 2 in-game years of 60 days each.
        private const float OriginalDays = 120f;
        private const int TicksPerHour = 2500;
        private const int TicksPerDay = 60000;

        private static RechargeSettingsDef settings;
        public static RechargeSettingsDef Settings
        {
            get
            {
                if (settings == null)
                {
                    settings = DefDatabase<RechargeSettingsDef>.GetNamedSilentFail("VREAC_Settings") ?? new RechargeSettingsDef();
                }
                return settings;
            }
        }

        public static Hediff_AndroidReactor Reactor(Pawn pawn)
        {
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff_AndroidReactor reactor = hediffs[i] as Hediff_AndroidReactor;
                if (reactor != null)
                {
                    return reactor;
                }
            }
            return null;
        }

        // Fast drain and charging apply only to our own androids: other androids (guests, traders,
        // raiders, prisoners) cannot use stands and would otherwise shut down after 3 days.
        public static bool IsOurs(Pawn pawn)
        {
            return pawn.Faction != null && pawn.Faction == Faction.OfPlayerSilentFail && !pawn.IsPrisoner;
        }

        public static bool IsPowered(Building_AndroidStand stand)
        {
            return stand.compPower != null && stand.compPower.PowerOn;
        }

        public static Building_AndroidStand PoweredStandUnder(Pawn pawn)
        {
            Building_AndroidStand stand = StandUnder(pawn);
            return stand != null && IsPowered(stand) ? stand : null;
        }

        public static Building_AndroidStand StandUnder(Pawn pawn)
        {
            if (!pawn.Spawned || pawn.pather.moving)
            {
                return null;
            }
            List<Thing> things = pawn.Position.GetThingList(pawn.Map);
            for (int i = 0; i < things.Count; i++)
            {
                Building_AndroidStand stand = things[i] as Building_AndroidStand;
                if (stand != null && stand.compPower != null)
                {
                    return stand;
                }
            }
            return null;
        }

        public static bool IsRepairingSelf(Pawn pawn)
        {
            return pawn.jobs != null && pawn.jobs.curDriver is JobDriver_RepairAndroid && pawn.CurJob.targetA.Thing == pawn;
        }

        public static bool IsCharging(Pawn pawn)
        {
            return PoweredStandUnder(pawn) != null && UsesStand(pawn);
        }

        // The android is on a stand in a way that should charge it (power is not checked).
        public static bool UsesStand(Pawn pawn)
        {
            if (!IsOurs(pawn))
            {
                return false;
            }
            Building_AndroidStand stand = StandUnder(pawn);
            if (stand == null || !ChargingAllowed(stand))
            {
                return false;
            }
            if (pawn.Downed)
            {
                return true;
            }
            JobDef job = pawn.CurJobDef;
            return job != null && (job.defName == "VREAC_ChargeAtStand" || job.defName == "VREA_FreeMemorySpace" || job.defName == "LayDown");
        }

        // How much charge the android gains in one interval, including subroutines.
        public static float ChargePerInterval(Pawn pawn)
        {
            float speed = 1f;
            if (HasGene(pawn, "VREAC_FastCharge"))
            {
                speed = Settings.fastChargeSpeed;
            }
            else if (HasGene(pawn, "VREAC_SlowCharge"))
            {
                speed = Settings.slowChargeSpeed;
            }
            return speed * Hediff_AndroidReactor.AndroidReactorTickRate / Math.Max(1f, Settings.hoursToCharge * TicksPerHour);
        }

        public static bool HasGene(Pawn pawn, string defName)
        {
            GeneDef def = DefDatabase<GeneDef>.GetNamedSilentFail(defName);
            return def != null && pawn.HasActiveGene(def);
        }

        // Medical stand: usable by any colony android, even a healthy one with no assignment.
        public static bool MedicalUsable(Building_AndroidStand stand)
        {
            return stand.Medical && !stand.ForPrisoners && stand.Faction == Faction.OfPlayerSilentFail && !stand.IsBurning();
        }

        public static void MaintainChargeEffect(Building_AndroidStand stand, Pawn pawn)
        {
            ThingDef moteDef = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_MechCharging");
            if (moteDef == null)
            {
                return;
            }
            StandOptions options = StandOptions.For(stand);
            if (options.chargeMote == null || options.chargeMote.Destroyed || options.chargeMotePawn != pawn)
            {
                options.chargeMote = MoteMaker.MakeAttachedOverlay(pawn, moteDef, Vector3.zero);
                options.chargeMotePawn = pawn;
            }
            if (options.chargeMote != null)
            {
                options.chargeMote.Maintain();
            }
        }

        public static bool ChargingAllowed(Building_AndroidStand stand)
        {
            return StandOptions.For(stand).allowCharging;
        }

        // Counts down to the next waste drop. Off the map, the drop waits until the android returns.
        public static void TickWaste(Pawn pawn, Hediff_AndroidReactor reactor)
        {
            int interval = (int)(Settings.wasteEveryDays * TicksPerDay);
            if (interval <= 0)
            {
                return;
            }
            WasteTimer timer = WasteTimer.For(reactor);
            if (timer.ticks < interval)
            {
                timer.ticks += Hediff_AndroidReactor.AndroidReactorTickRate;
            }
            if (timer.ticks < interval || !pawn.Spawned)
            {
                return;
            }
            timer.ticks = 0;
            if (pawn.HasActiveGene(VREA_DefOf.VREA_ZeroWaste))
            {
                return;
            }
            Thing waste = ThingMaker.MakeThing(ThingDefOf.Wastepack, null);
            waste.stackCount = pawn.HasActiveGene(VREA_DefOf.VREA_ExtraWaste) ? 15 : 5;
            GenPlace.TryPlaceThing(waste, pawn.Position, pawn.Map, ThingPlaceMode.Near, null, null, null, 1);
        }

        // By how much to scale what the original code did to the charge in one interval.
        public static float DrainFactor(Pawn pawn, Hediff_AndroidReactor reactor)
        {
            float factor = OriginalDays / Math.Max(0.1f, Settings.daysPerCharge);
            if (!Settings.useGeneEfficiency)
            {
                float genes = reactor.PowerEfficiencyDrainMultiplier;
                if (genes > 0f)
                {
                    factor /= genes;
                }
            }
            return factor;
        }

        // A free powered stand: the one assigned to the patient first, then the closest available.
        public static Building_AndroidStand FindStand(Pawn worker, Pawn patient)
        {
            Building_AndroidStand best = null;
            float bestScore = float.MaxValue;
            foreach (Building_AndroidStand stand in Building_AndroidStand.stands)
            {
                if (!CanUse(stand, worker, patient))
                {
                    continue;
                }
                float dx = stand.Position.x - patient.Position.x;
                float dz = stand.Position.z - patient.Position.z;
                float score = dx * dx + dz * dz;
                foreach (Pawn owner in stand.CompAssignableToPawn.AssignedPawns)
                {
                    if (owner == patient)
                    {
                        score = -1f;
                    }
                }
                // Medical stands are taken last.
                if (stand.Medical && score >= 0f)
                {
                    score += 1000000f;
                }
                if (score < bestScore)
                {
                    best = stand;
                    bestScore = score;
                }
            }
            return best;
        }

        public static bool CanUse(Building_AndroidStand stand, Pawn worker, Pawn patient)
        {
            if (!stand.Spawned || stand.Map != worker.Map || !IsPowered(stand) || !ChargingAllowed(stand) || stand.IsForbidden(worker))
            {
                return false;
            }
            List<Thing> things = stand.Position.GetThingList(stand.Map);
            for (int i = 0; i < things.Count; i++)
            {
                Pawn other = things[i] as Pawn;
                if (other != null && other != patient && other != worker && other.IsAndroid() && !other.pather.moving)
                {
                    return false;
                }
            }
            return (stand.Medical ? MedicalUsable(stand) : RestUtility.CanUseBedNow(stand, patient, false, false, null))
                && worker.CanReserveAndReach(stand, PathEndMode.OnCell, Danger.Deadly, 1, -1, null, false);
        }
    }

    [StaticConstructorOnStartup]
    public static class Startup
    {
        static Startup()
        {
            new Harmony("local.vreandroids.recharge").PatchAll();
        }
    }

    [HarmonyPatch(typeof(Hediff_AndroidReactor), "TickInterval")]
    public static class Reactor_TickInterval_Patch
    {
        public static void Prefix(Hediff_AndroidReactor __instance, out float __state)
        {
            __state = __instance.Energy;
        }

        public static void Postfix(Hediff_AndroidReactor __instance, int delta, float __state)
        {
            Pawn pawn = __instance.pawn;
            if (!pawn.IsHashIntervalTick(Hediff_AndroidReactor.AndroidReactorTickRate, delta) || !Recharge.IsOurs(pawn))
            {
                return;
            }
            Recharge.TickWaste(pawn, __instance);
            if (Recharge.IsCharging(pawn))
            {
                __instance.Energy = __state + Recharge.ChargePerInterval(pawn);
            }
            else if (Recharge.Settings.fastDrainOffMap || pawn.MapHeld != null)
            {
                float change = (__instance.Energy - __state) * Recharge.DrainFactor(pawn, __instance);
                // Repairing yourself drains the reactor much faster. Solar gain is not multiplied.
                if (change < 0f && Recharge.IsRepairingSelf(pawn))
                {
                    change *= Math.Max(1f, Recharge.Settings.selfRepairDrain);
                }
                __instance.Energy = __state + change;
            }
        }
    }

    [HarmonyPatch(typeof(Hediff_AndroidReactor), "ExposeData")]
    public static class Reactor_ExposeData_Patch
    {
        public static void Postfix(Hediff_AndroidReactor __instance)
        {
            Scribe_Values.Look(ref WasteTimer.For(__instance).ticks, "vreacWasteTicks", 0, false);
        }
    }

    [HarmonyPatch(typeof(Building_Bed), "ExposeData")]
    public static class Stand_ExposeData_Patch
    {
        public static void Postfix(Building_Bed __instance)
        {
            if (__instance is Building_AndroidStand)
            {
                StandOptions options = StandOptions.For(__instance);
                Scribe_Values.Look(ref options.allowCharging, "vreacAllowCharging", true, false);
                Scribe_Values.Look(ref options.allowMemory, "vreacAllowMemory", true, false);
            }
        }
    }

    [HarmonyPatch(typeof(Building_Bed), "GetGizmos")]
    public static class Stand_Gizmos_Patch
    {
        public static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result, Building_Bed __instance)
        {
            foreach (Gizmo gizmo in __result)
            {
                yield return gizmo;
            }
            Building_AndroidStand stand = __instance as Building_AndroidStand;
            if (stand == null || stand.Faction != Faction.OfPlayerSilentFail)
            {
                yield break;
            }
            StandOptions options = StandOptions.For(stand);
            // An android stand spot has no power, so it cannot charge.
            if (stand.compPower != null)
            {
                Command_Toggle charging = new Command_Toggle();
                charging.defaultLabel = "VREAC.AllowCharging".Translate();
                charging.defaultDesc = "VREAC.AllowChargingDesc".Translate();
                charging.icon = ContentFinder<Texture2D>.Get("UI/Icons/Genes/Hardware/Gene_Power", true);
                charging.isActive = () => options.allowCharging;
                charging.toggleAction = delegate { options.allowCharging = !options.allowCharging; };
                yield return charging;
            }
            Command_Toggle memory = new Command_Toggle();
            memory.defaultLabel = "VREAC.AllowMemory".Translate();
            memory.defaultDesc = "VREAC.AllowMemoryDesc".Translate();
            memory.icon = ContentFinder<Texture2D>.Get("UI/Icons/Genes/Hardware/Gene_MemoryProcessing", true);
            memory.isActive = () => options.allowMemory;
            memory.toggleAction = delegate { options.allowMemory = !options.allowMemory; };
            yield return memory;
        }
    }

    // Disabling memory freeing: both the AI and the right-click menu use this check.
    [HarmonyPatch(typeof(Building_AndroidStand), "CannotUseNowReason")]
    public static class Stand_CannotUse_Patch
    {
        public static void Postfix(Building_AndroidStand __instance, Pawn selPawn, ref string __result)
        {
            if (__result != null && Recharge.IsOurs(selPawn) && Recharge.MedicalUsable(__instance)
                && __result == (string)"VREA.CannotUse".Translate())
            {
                __result = null;
            }
            if (__result == null && !StandOptions.For(__instance).allowMemory)
            {
                __result = "VREAC.MemoryDisabled".Translate();
            }
        }
    }

    // Memory freeing already in progress is also interrupted when disabled.
    [HarmonyPatch(typeof(JobDriver_FreeMemorySpace), "MakeNewToils")]
    public static class FreeMemory_FailOn_Patch
    {
        public static void Postfix(JobDriver_FreeMemorySpace __instance)
        {
            __instance.FailOn(() => __instance.AndroidStand != null && !StandOptions.For(__instance.AndroidStand).allowMemory);
        }
    }

    [HarmonyPatch(typeof(Building_AndroidStand), "Tick")]
    public static class Stand_PowerUse_Patch
    {
        private static readonly MethodInfo SetPowerOutput = AccessTools.PropertySetter(typeof(CompPowerTrader), "PowerOutput");

        public static void Postfix(Building_AndroidStand __instance)
        {
            if (__instance.compPower == null || !__instance.Spawned)
            {
                return;
            }
            // A medical stand is not assigned to anyone.
            if (__instance.Medical && __instance.CompAssignableToPawn.AssignedPawnsForReading.Count > 0)
            {
                foreach (Pawn owner in new List<Pawn>(__instance.CompAssignableToPawn.AssignedPawnsForReading))
                {
                    __instance.CompAssignableToPawn.ForceRemovePawn(owner);
                }
            }
            // The higher power draw stays even when power is lost: otherwise on a weak grid
            // the stand would turn on at idle draw, immediately demand charging draw and turn off again.
            float watts = Recharge.Settings.idlePower;
            List<Thing> things = __instance.Position.GetThingList(__instance.Map);
            for (int i = 0; i < things.Count; i++)
            {
                Pawn pawn = things[i] as Pawn;
                if (pawn == null || !pawn.IsAndroid() || !Recharge.UsesStand(pawn))
                {
                    continue;
                }
                Hediff_AndroidReactor reactor = Recharge.Reactor(pawn);
                if (reactor != null && reactor.Energy < 1f)
                {
                    watts = Recharge.Settings.chargingPower;
                    if (Recharge.IsPowered(__instance))
                    {
                        Recharge.MaintainChargeEffect(__instance, pawn);
                    }
                    break;
                }
            }
            // Power consumption is set as negative output.
            SetPowerOutput.Invoke(__instance.compPower, new object[] { -watts });
        }
    }

    [HarmonyPatch(typeof(Alert_AndroidsLowOnPower), "get_Culprits")]
    public static class Alert_Threshold_Patch
    {
        public static void Postfix(List<Pawn> __result)
        {
            for (int i = __result.Count - 1; i >= 0; i--)
            {
                Hediff_AndroidReactor reactor = Recharge.Reactor(__result[i]);
                if (reactor != null && reactor.Energy >= Recharge.Settings.alertBelow)
                {
                    __result.RemoveAt(i);
                }
            }
        }
    }

    [HarmonyPatch(typeof(Building_AndroidStand), "GetFloatMenuOptions")]
    public static class Stand_FloatMenu_Patch
    {
        public static IEnumerable<FloatMenuOption> Postfix(IEnumerable<FloatMenuOption> __result, Building_AndroidStand __instance, Pawn selPawn)
        {
            foreach (FloatMenuOption option in __result)
            {
                yield return option;
            }
            if (__instance.compPower == null || !Recharge.IsOurs(selPawn))
            {
                yield break;
            }
            Hediff_AndroidReactor reactor = Recharge.Reactor(selPawn);
            if (reactor == null)
            {
                yield break;
            }
            string label = "VREAC.Charge".Translate();
            string reason = null;
            if (reactor.Energy >= 0.99f)
            {
                reason = "VREAC.FullyCharged".Translate();
            }
            else if (!Recharge.ChargingAllowed(__instance))
            {
                reason = "VREAC.ChargingDisabled".Translate();
            }
            else if (!Recharge.CanUse(__instance, selPawn, selPawn))
            {
                reason = !Recharge.IsPowered(__instance) ? (string)"NoPower".Translate() : (string)"VREA.CannotUse".Translate();
            }
            Action action = null;
            if (reason == null)
            {
                Building_AndroidStand stand = __instance;
                action = delegate
                {
                    JobDef def = DefDatabase<JobDef>.GetNamedSilentFail("VREAC_ChargeAtStand");
                    selPawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(def, stand), null, false);
                };
            }
            else
            {
                label = label + ": " + reason;
            }
            yield return new FloatMenuOption(label, action, MenuOptionPriority.Default, null, null, 0f, null, null, true, 0);
        }
    }

    [HarmonyPatch(typeof(Alert_AndroidsLowOnPower), "GetExplanation")]
    public static class Alert_Explanation_Patch
    {
        public static void Postfix(Alert_AndroidsLowOnPower __instance, ref TaggedString __result)
        {
            MethodInfo getter = AccessTools.Method(typeof(Alert_AndroidsLowOnPower), "get_Culprits", null, null);
            List<Pawn> culprits = (List<Pawn>)getter.Invoke(__instance, null);
            TaggedString text = "VREAC.AlertDesc".Translate() + "\n";
            for (int i = 0; i < culprits.Count; i++)
            {
                text = text + "\n  - " + (string)culprits[i].NameShortColored;
            }
            __result = text;
        }
    }

    public class JobGiver_ChargeAtStand : ThinkNode_JobGiver
    {
        private static bool NeedsCharge(Pawn pawn)
        {
            if (!Recharge.IsOurs(pawn))
            {
                return false;
            }
            Hediff_AndroidReactor reactor = Recharge.Reactor(pawn);
            return reactor != null && reactor.Energy <= Recharge.Settings.autoChargeAt;
        }

        public override float GetPriority(Pawn pawn)
        {
            // Slightly below memory freeing (999), which only takes a few seconds.
            return NeedsCharge(pawn) ? 998f : 0f;
        }

        public override Job TryGiveJob(Pawn pawn)
        {
            if (!NeedsCharge(pawn))
            {
                return null;
            }
            Building_AndroidStand stand = Recharge.FindStand(pawn, pawn);
            if (stand == null)
            {
                return null;
            }
            return JobMaker.MakeJob(DefDatabase<JobDef>.GetNamedSilentFail("VREAC_ChargeAtStand"), stand);
        }
    }

    public class JobDriver_ChargeAtStand : JobDriver
    {
        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            return pawn.Reserve(job.targetA, job, 1, -1, null, errorOnFailed, false);
        }

        public override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedNullOrForbidden(TargetIndex.A);
            this.FailOnBurningImmobile(TargetIndex.A);
            this.FailOn(() => !Recharge.IsPowered((Building_AndroidStand)job.targetA.Thing)
                || !Recharge.ChargingAllowed((Building_AndroidStand)job.targetA.Thing));
            yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.OnCell, false);
            Toil charge = ToilMaker.MakeToil("VREAC_Charge");
            charge.initAction = delegate { charge.actor.pather.StopDead(); };
            charge.tickIntervalAction = delegate(int delta)
            {
                charge.actor.Rotation = Rot4.South;
                Hediff_AndroidReactor reactor = Recharge.Reactor(charge.actor);
                if (reactor == null || reactor.Energy >= 1f)
                {
                    EndJobWith(JobCondition.Succeeded);
                }
            };
            charge.defaultCompleteMode = ToilCompleteMode.Never;
            charge.handlingFacing = true;
            yield return charge;
        }
    }

    public class WorkGiver_CarryToStand : WorkGiver_Scanner
    {
        public override PathEndMode PathEndMode
        {
            get { return PathEndMode.OnCell; }
        }

        public override Danger MaxPathDanger(Pawn pawn)
        {
            return Danger.Deadly;
        }

        public override IEnumerable<Thing> PotentialWorkThingsGlobal(Pawn pawn)
        {
            foreach (Pawn other in pawn.Map.mapPawns.SpawnedPawnsInFaction(pawn.Faction))
            {
                if (other.Downed)
                {
                    yield return other;
                }
            }
        }

        private static bool IsAlreadyCharging(Pawn patient)
        {
            Building_AndroidStand under = Recharge.PoweredStandUnder(patient);
            return under != null && Recharge.ChargingAllowed(under);
        }

        public override Job JobOnThing(Pawn pawn, Thing t, bool forced)
        {
            Pawn patient = t as Pawn;
            if (patient == null || patient == pawn || !patient.Downed || !Recharge.IsOurs(patient) || !patient.IsAndroid())
            {
                return null;
            }
            Hediff_AndroidReactor reactor = Recharge.Reactor(patient);
            if (reactor == null || reactor.Energy > Recharge.Settings.autoChargeAt || IsAlreadyCharging(patient))
            {
                return null;
            }
            if (patient.IsForbidden(pawn) || !pawn.CanReserveAndReach(patient, PathEndMode.OnCell, Danger.Deadly, 1, -1, null, forced))
            {
                return null;
            }
            Building_AndroidStand stand = Recharge.FindStand(pawn, patient);
            if (stand == null)
            {
                return null;
            }
            Job job = JobMaker.MakeJob(DefDatabase<JobDef>.GetNamedSilentFail("VREAC_CarryToStand"), patient, stand);
            job.count = 1;
            return job;
        }
    }

    public class JobDriver_CarryToStand : JobDriver
    {
        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            return pawn.Reserve(job.targetA, job, 1, -1, null, errorOnFailed, false)
                && pawn.Reserve(job.targetB, job, 1, -1, null, errorOnFailed, false);
        }

        public override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDestroyedNullOrForbidden(TargetIndex.A);
            this.FailOnDespawnedNullOrForbidden(TargetIndex.B);
            this.FailOn(() => !Recharge.IsPowered((Building_AndroidStand)job.targetB.Thing)
                || !Recharge.ChargingAllowed((Building_AndroidStand)job.targetB.Thing));
            Toil goToPatient = Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.ClosestTouch, false);
            goToPatient.FailOnDespawnedNullOrForbidden(TargetIndex.A);
            yield return goToPatient;
            yield return Toils_Haul.StartCarryThing(TargetIndex.A, false, false, false, true, false);
            yield return Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.Touch, false);
            Toil putDown = ToilMaker.MakeToil("VREAC_PutOnStand");
            putDown.initAction = delegate
            {
                Building_AndroidStand stand = (Building_AndroidStand)job.targetB.Thing;
                Thing dropped;
                if (!pawn.carryTracker.TryDropCarriedThing(stand.Position, ThingPlaceMode.Direct, out dropped, null))
                {
                    return;
                }
                Pawn patient = dropped as Pawn;
                if (patient != null)
                {
                    // Put the android on the stand the same way the game tucks a patient into bed.
                    AccessTools.Method(typeof(Pawn_JobTracker), "Notify_TuckedIntoBed", null, null)
                        .Invoke(patient.jobs, new object[] { stand });
                }
            };
            putDown.defaultCompleteMode = ToilCompleteMode.Instant;
            yield return putDown;
        }
    }
}
