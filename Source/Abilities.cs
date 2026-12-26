using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using VREAndroids;

namespace VREAndroidsRecharge
{
    // ----- Battery for a downed android -----

    public class FloatMenuOptionProvider_GiveBattery : FloatMenuOptionProvider
    {
        public override bool Drafted { get { return true; } }
        public override bool Undrafted { get { return true; } }
        public override bool Multiselect { get { return false; } }
        public override bool RequiresManipulation { get { return true; } }

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Pawn clickedPawn, FloatMenuContext context)
        {
            Pawn giver = context.FirstSelectedPawn;
            if (giver == clickedPawn || !clickedPawn.Downed || !clickedPawn.IsAndroid() || Recharge.Reactor(clickedPawn) == null)
            {
                yield break;
            }
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.GetCompProperties<CompProperties_AndroidBattery>() == null)
                {
                    continue;
                }
                Thing battery = FindBattery(giver, clickedPawn, def);
                if (battery == null)
                {
                    continue;
                }
                string label = "VREAC.GiveBattery".Translate(clickedPawn.LabelShort, def.label);
                AcceptanceReport report = battery.TryGetComp<CompUseEffect_AndroidBattery>().CanBeUsedBy(clickedPawn);
                if (!report.Accepted)
                {
                    yield return new FloatMenuOption(label + ": " + report.Reason, null);
                }
                else if (!giver.CanReserveAndReach(clickedPawn, PathEndMode.ClosestTouch, Danger.Deadly, 1, -1, null, true))
                {
                    yield return new FloatMenuOption(label + ": " + "NoPath".Translate(), null);
                }
                else
                {
                    Pawn patient = clickedPawn;
                    yield return new FloatMenuOption(label, delegate
                    {
                        Job job = JobMaker.MakeJob(DefDatabase<JobDef>.GetNamedSilentFail("VREAC_GiveBattery"), battery, patient);
                        job.count = 1;
                        giver.jobs.TryTakeOrderedJob(job, null, false);
                    });
                }
            }
        }

        // From own inventory first, then from the downed android's, then the closest one on the map.
        private static Thing FindBattery(Pawn giver, Pawn patient, ThingDef def)
        {
            Thing found = InInventory(giver, def) ?? InInventory(patient, def);
            if (found != null)
            {
                return found;
            }
            return GenClosest.ClosestThingReachable(giver.Position, giver.Map, ThingRequest.ForDef(def),
                PathEndMode.ClosestTouch, TraverseParms.For(giver), 9999f,
                t => !t.IsForbidden(giver) && giver.CanReserve(t, 10, 1));
        }

        private static Thing InInventory(Pawn pawn, ThingDef def)
        {
            if (pawn.inventory == null)
            {
                return null;
            }
            foreach (Thing thing in pawn.inventory.innerContainer)
            {
                if (thing.def == def)
                {
                    return thing;
                }
            }
            return null;
        }
    }

    // A = battery, B = android.
    public class JobDriver_GiveBattery : JobDriver
    {
        private const int UseTicks = 120;

        private Pawn Patient { get { return (Pawn)job.targetB.Thing; } }

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            if (job.targetA.Thing.Spawned && !pawn.Reserve(job.targetA, job, 10, 1, null, errorOnFailed, false))
            {
                return false;
            }
            return pawn.Reserve(job.targetB, job, 1, -1, null, errorOnFailed, false);
        }

        public override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedNullOrForbidden(TargetIndex.B);
            this.FailOn(() => job.targetA.Thing == null || job.targetA.Thing.Destroyed || !Patient.Downed);
            Toil goToPatient = Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.ClosestTouch, false);
            // A battery from an inventory is already carried.
            yield return Toils_Jump.JumpIf(goToPatient, () => !job.targetA.Thing.Spawned);
            yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.ClosestTouch, false);
            yield return Toils_Haul.StartCarryThing(TargetIndex.A, false, false, false, true, false);
            yield return goToPatient;
            Toil wait = Toils_General.Wait(UseTicks, TargetIndex.B);
            wait.WithProgressBarToilDelay(TargetIndex.B);
            yield return wait;
            yield return Toils_General.Do(delegate { Batteries.Consume(Patient, job.targetA.Thing); });
        }
    }

    // ----- Charge transfer -----

    public static class Transfer
    {
        public const string Gene = "VREAC_EnergyTransfer";

        // Why the transfer is impossible, or null.
        public static string CannotReason(Pawn donor, Pawn recipient)
        {
            Hediff_AndroidReactor from = Recharge.Reactor(donor);
            Hediff_AndroidReactor to = Recharge.Reactor(recipient);
            if (from == null || to == null)
            {
                return "VREAC.OnlyAndroids".Translate();
            }
            if (to.Energy >= 0.99f)
            {
                return "VREAC.FullyCharged".Translate();
            }
            if (from.Energy <= Recharge.Settings.transferDonorReserve + 0.01f)
            {
                return "VREAC.TransferTooLow".Translate();
            }
            return null;
        }
    }

    public class FloatMenuOptionProvider_TransferCharge : FloatMenuOptionProvider
    {
        public override bool Drafted { get { return true; } }
        public override bool Undrafted { get { return true; } }
        public override bool Multiselect { get { return false; } }

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Pawn clickedPawn, FloatMenuContext context)
        {
            Pawn donor = context.FirstSelectedPawn;
            if (donor == clickedPawn || !donor.IsAndroid() || !Recharge.IsOurs(donor) || !Recharge.HasGene(donor, Transfer.Gene)
                || !clickedPawn.IsAndroid() || Recharge.Reactor(clickedPawn) == null
                || (!clickedPawn.Downed && clickedPawn.HostileTo(donor)))
            {
                yield break;
            }
            string label = "VREAC.TransferCharge".Translate(clickedPawn.LabelShort);
            string reason = Transfer.CannotReason(donor, clickedPawn);
            if (reason == null && !donor.CanReserveAndReach(clickedPawn, PathEndMode.Touch, Danger.Deadly, 1, -1, null, true))
            {
                reason = "NoPath".Translate();
            }
            if (reason != null)
            {
                yield return new FloatMenuOption(label + ": " + reason, null);
                yield break;
            }
            Pawn recipient = clickedPawn;
            yield return new FloatMenuOption(label, delegate
            {
                JobDef def = DefDatabase<JobDef>.GetNamedSilentFail("VREAC_TransferCharge");
                donor.jobs.TryTakeOrderedJob(JobMaker.MakeJob(def, recipient), null, false);
            });
        }
    }

    public class JobDriver_TransferCharge : JobDriver
    {
        private const int TicksPerHour = 2500;

        private Pawn Recipient { get { return (Pawn)job.targetA.Thing; } }

        public override bool TryMakePreToilReservations(bool errorOnFailed)
        {
            return pawn.Reserve(job.targetA, job, 1, -1, null, errorOnFailed, false);
        }

        public override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOnDespawnedNullOrForbidden(TargetIndex.A);
            yield return Toils_Goto.GotoThing(TargetIndex.A, PathEndMode.Touch, false);
            Toil transfer = ToilMaker.MakeToil("VREAC_Transfer");
            transfer.initAction = delegate { pawn.pather.StopDead(); };
            transfer.tickIntervalAction = delegate(int delta)
            {
                Pawn recipient = Recipient;
                Hediff_AndroidReactor from = Recharge.Reactor(pawn);
                Hediff_AndroidReactor to = Recharge.Reactor(recipient);
                if (from == null || to == null || to.Energy >= 0.999f)
                {
                    EndJobWith(JobCondition.Succeeded);
                    return;
                }
                // The recipient stays in place while the transfer is going on.
                if (!recipient.Downed && recipient.CurJobDef != JobDefOf.Wait_MaintainPosture && recipient.CurJobDef != JobDefOf.LayDown
                    && recipient.CurJobDef?.defName != "VREAC_ChargeAtStand")
                {
                    PawnUtility.ForceWait(recipient, TicksPerHour, null, true, false);
                }
                pawn.rotationTracker.FaceTarget(recipient);
                float efficiency = Math.Max(0.01f, Math.Min(1f, Recharge.Settings.transferEfficiency));
                // This is what the recipient gains; the donor spends more to cover the losses.
                float speed = delta / Math.Max(1f, Recharge.Settings.transferHours * TicksPerHour) / efficiency;
                float amount = Math.Min(speed, Math.Min(from.Energy - Recharge.Settings.transferDonorReserve,
                    (1f - to.Energy) / efficiency));
                if (amount <= 0f)
                {
                    EndJobWith(JobCondition.Succeeded);
                    return;
                }
                from.Energy = from.Energy - amount;
                to.Energy = to.Energy + amount * efficiency;
            };
            transfer.AddFinishAction(delegate
            {
                Pawn recipient = Recipient;
                if (recipient != null && recipient.Spawned && !recipient.Downed && recipient.CurJobDef == JobDefOf.Wait_MaintainPosture)
                {
                    recipient.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }
            });
            transfer.FailOn(() => !pawn.Position.AdjacentTo8WayOrInside(Recipient));
            transfer.WithProgressBar(TargetIndex.A, () =>
            {
                Hediff_AndroidReactor to = Recharge.Reactor(Recipient);
                return to != null ? to.Energy : 0f;
            });
            transfer.defaultCompleteMode = ToilCompleteMode.Never;
            transfer.handlingFacing = true;
            yield return transfer;
        }
    }

    // ----- Bioreactor -----

    public static class Fuel
    {
        public const string Gene = "VREAC_Bioreactor";

        public static bool CanUseFuel(Pawn pawn)
        {
            return pawn.IsAndroid() && Recharge.IsOurs(pawn) && Recharge.HasGene(pawn, Gene) && Recharge.Reactor(pawn) != null;
        }

        // Nutrient paste (including modded) does not charge the reactor.
        public static bool IsPaste(ThingDef def)
        {
            return def.defName.Contains("NutrientPaste");
        }

        public static float Charge(float nutrition)
        {
            return nutrition / Math.Max(0.1f, Recharge.Settings.bioNutritionPerCharge);
        }

        public static bool IsFood(ThingDef def)
        {
            return def.ingestible != null && def.IsNutritionGivingIngestible && !def.IsDrug && !def.IsCorpse && !IsPaste(def)
                && def.ingestible.HumanEdible && def.ingestible.preferability >= FoodPreferability.DesperateOnly;
        }

        // Lower is preferred: simple meals, awful ones, raw food, expensive meals and "desperate" food last.
        private static int Rank(ThingDef def)
        {
            switch (def.ingestible.preferability)
            {
                case FoodPreferability.MealSimple: return 0;
                case FoodPreferability.MealAwful: return 1;
                case FoodPreferability.MealFine: return 3;
                case FoodPreferability.MealLavish: return 4;
                case FoodPreferability.DesperateOnly:
                case FoodPreferability.DesperateOnlyForHumanlikes: return 5;
                default: return 2;
            }
        }

        // An awakened android picks food like a normal pawn, using the game's own calculation
        // (taste, mood, traits, distance). Others use a simple rank. Lower is better.
        private static float Score(Pawn pawn, Thing thing, bool awakened)
        {
            if (awakened)
            {
                float dist = thing.Spawned ? (thing.Position - pawn.Position).LengthManhattan : 0f;
                return -FoodUtility.FoodOptimality(pawn, thing, thing.def, dist, false);
            }
            float score = Rank(thing.def) * 1000000f;
            if (thing.Spawned)
            {
                score += (thing.Position - pawn.Position).LengthHorizontalSquared;
            }
            return score;
        }

        public static Thing Best(Pawn pawn, IEnumerable<Thing> things, Predicate<Thing> allowed)
        {
            Thing best = null;
            float bestScore = float.MaxValue;
            bool awakened = pawn.IsAwakened();
            foreach (Thing thing in things)
            {
                if (!IsFood(thing.def))
                {
                    continue;
                }
                float score = Score(pawn, thing, awakened);
                if (score < bestScore && (allowed == null || allowed(thing)))
                {
                    best = thing;
                    bestScore = score;
                }
            }
            return best;
        }

        // How many items to eat at once without wasting food.
        public static int Count(Pawn pawn, Thing food)
        {
            float nutrition = Math.Max(0.001f, food.GetStatValue(StatDefOf.Nutrition));
            float missing = 1f - Recharge.Reactor(pawn).Energy;
            int count = (int)(missing * Recharge.Settings.bioNutritionPerCharge / nutrition);
            return Math.Max(1, Math.Min(count, food.stackCount));
        }

        // Whether the diet tab allows it.
        public static bool DietAllows(Pawn pawn, Thing food)
        {
            FoodPolicy policy = pawn.foodRestriction?.GetCurrentRespectedRestriction(pawn);
            return policy == null || policy.Allows(food);
        }

        // Whether this food hurts mood, based on the thoughts the game itself would give for it.
        public static bool WorsensMood(Pawn pawn, Thing food)
        {
            float mood = 0f;
            foreach (FoodUtility.ThoughtFromIngesting entry in FoodUtility.ThoughtsFromIngesting(pawn, food, food.def))
            {
                if (entry.thought.stages != null && entry.thought.stages.Count > 0)
                {
                    mood += entry.thought.stages[0].baseMoodEffect;
                }
            }
            return mood < 0f;
        }

        // The vanilla "eat" job: table, food thoughts and everything else, same as for humans.
        public static Job MakeJob(Pawn pawn, Thing food)
        {
            Job job = JobMaker.MakeJob(JobDefOf.Ingest, food);
            job.count = Math.Max(1, Math.Min(Count(pawn, food), food.def.ingestible.maxNumToIngestAtOnce));
            return job;
        }
    }

    public class JobGiver_EatFuel : ThinkNode_JobGiver
    {
        public override float GetPriority(Pawn pawn)
        {
            if (!Fuel.CanUseFuel(pawn))
            {
                return 0f;
            }
            float energy = Recharge.Reactor(pawn).Energy;
            // At critical charge, food matters more than going to a stand (998).
            if (energy <= Recharge.Settings.autoChargeAt)
            {
                return 998.5f;
            }
            return energy <= Recharge.Settings.bioEatAt ? 9.4f : 0f;
        }

        public override Job TryGiveJob(Pawn pawn)
        {
            if (!Fuel.CanUseFuel(pawn) || pawn.Map == null || Recharge.Reactor(pawn).Energy > Recharge.Settings.bioEatAt)
            {
                return null;
            }
            IEnumerable<Thing> carried = pawn.inventory != null ? pawn.inventory.innerContainer : Enumerable.Empty<Thing>();
            IEnumerable<Thing> onMap = pawn.Map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree);
            Predicate<Thing> allowed = t => Fuel.DietAllows(pawn, t)
                && (!t.Spawned || (!t.IsForbidden(pawn) && t.IsSociallyProper(pawn)
                    && pawn.CanReserveAndReach(t, PathEndMode.ClosestTouch, Danger.Some, 10, 1)));
            Thing food;
            if (pawn.IsAwakened())
            {
                IEnumerable<Thing> all = carried.Concat(onMap);
                food = Fuel.Best(pawn, all, t => allowed(t) && !Fuel.WorsensMood(pawn, t));
                // Food that hurts mood ranks below a stand: take it only if there is no stand.
                if (food == null && Recharge.FindStand(pawn, pawn) == null)
                {
                    food = Fuel.Best(pawn, all, allowed);
                }
            }
            else
            {
                food = Fuel.Best(pawn, carried, allowed) ?? Fuel.Best(pawn, onMap, allowed);
            }
            return food == null ? null : Fuel.MakeJob(pawn, food);
        }
    }

    // All eating goes through the game's Thing.Ingested: the charge is added here.
    [HarmonyPatch(typeof(Thing), "Ingested")]
    public static class Fuel_Ingested_Patch
    {
        private static bool Applies(Thing food, Pawn ingester)
        {
            return ingester != null && ingester.IsAndroid() && Recharge.HasGene(ingester, Fuel.Gene)
                && Recharge.Reactor(ingester) != null && food.def.IsNutritionGivingIngestible
                && !food.def.IsDrug && !Fuel.IsPaste(food.def);
        }

        // An android's food need is always "full", so the game would only let it eat one item.
        public static void Prefix(Thing __instance, Pawn ingester, ref float nutritionWanted)
        {
            if (!Applies(__instance, ingester))
            {
                return;
            }
            float nutrition = __instance.GetStatValue(StatDefOf.Nutrition);
            if (nutrition > 0f)
            {
                nutritionWanted = (Fuel.Count(ingester, __instance) - 0.5f) * nutrition;
            }
        }

        public static void Postfix(Thing __instance, Pawn ingester, float __result)
        {
            if (__result <= 0f || !Applies(__instance, ingester))
            {
                return;
            }
            Hediff_AndroidReactor reactor = Recharge.Reactor(ingester);
            reactor.Energy = reactor.Energy + Fuel.Charge(__result);
        }
    }

    // VRE Android hides the diet button for androids. With a bioreactor it is needed.
    [StaticConstructorOnStartup]
    public static class FoodPolicyButtonRestore
    {
        static FoodPolicyButtonRestore()
        {
            LongEventHandler.ExecuteWhenFinished(delegate
            {
                var original = AccessTools.Method(typeof(PawnColumnWorker_FoodRestriction), "DoAssignFoodRestrictionButtons");
                var prefix = AccessTools.Method("VREAndroids.PawnColumnWorker_FoodRestriction_DoAssignFoodRestrictionButtons_Patch:Prefix");
                if (original == null || prefix == null)
                {
                    Log.Warning("[VREAC] Could not restore the food policy button for androids.");
                    return;
                }
                Harmony harmony = new Harmony("local.vreandroids.recharge");
                harmony.Unpatch(original, prefix);
                harmony.Patch(original, prefix: new HarmonyMethod(typeof(FoodPolicyButtonRestore), nameof(Button)));
            });
        }

        // Unity types are not named here: the game and VRE Android assemblies may reference them differently,
        // which breaks compilation. So take all arguments at once and call the VRE method by reflection.
        public static bool Button(Pawn pawn, object[] __args)
        {
            if (pawn.IsAndroid() && !Recharge.HasGene(pawn, Fuel.Gene))
            {
                MethodInfo label = AccessTools.Method("VREAndroids.PawnColumnWorker_FoodRestriction_DoAssignFoodRestrictionButtons_Patch:ButtonOverride");
                return label == null || (bool)label.Invoke(null, __args);
            }
            return true;
        }
    }

    // Right-click order on food.
    public class FloatMenuOptionProvider_EatFuel : FloatMenuOptionProvider
    {
        public override bool Drafted { get { return true; } }
        public override bool Undrafted { get { return true; } }
        public override bool Multiselect { get { return false; } }

        public override IEnumerable<FloatMenuOption> GetOptionsFor(Thing clickedThing, FloatMenuContext context)
        {
            Pawn pawn = context.FirstSelectedPawn;
            if (!Fuel.CanUseFuel(pawn) || !Fuel.IsFood(clickedThing.def))
            {
                yield break;
            }
            string label = "VREAC.EatFuel".Translate(clickedThing.LabelShort);
            if (Recharge.Reactor(pawn).Energy >= 0.99f)
            {
                yield return new FloatMenuOption(label + ": " + "VREAC.FullyCharged".Translate(), null);
            }
            else if (clickedThing.IsForbidden(pawn)
                || !pawn.CanReserveAndReach(clickedThing, PathEndMode.ClosestTouch, Danger.Deadly, 10, 1, null, true))
            {
                yield return new FloatMenuOption(label + ": " + "NoPath".Translate(), null);
            }
            else
            {
                Thing food = clickedThing;
                yield return new FloatMenuOption(label, delegate
                {
                    pawn.jobs.TryTakeOrderedJob(Fuel.MakeJob(pawn, food), null, false);
                });
            }
        }
    }

    // Caravans have no jobs: food is consumed straight from the caravan inventory.
    [HarmonyPatch(typeof(Hediff_AndroidReactor), "TickInterval")]
    public static class Fuel_Caravan_Patch
    {
        [HarmonyPriority(Priority.Low)]
        public static void Postfix(Hediff_AndroidReactor __instance, int delta)
        {
            Pawn pawn = __instance.pawn;
            if (!pawn.IsHashIntervalTick(Hediff_AndroidReactor.AndroidReactorTickRate, delta)
                || pawn.Spawned || pawn.MapHeld != null
                || __instance.Energy > Recharge.Settings.bioEatAt || !Fuel.CanUseFuel(pawn))
            {
                return;
            }
            Caravan caravan = pawn.GetCaravan();
            if (caravan == null)
            {
                return;
            }
            List<Thing> items = CaravanInventoryUtility.AllInventoryItems(caravan);
            Predicate<Thing> allowed = t => Fuel.DietAllows(pawn, t);
            Thing food = null;
            if (pawn.IsAwakened())
            {
                food = Fuel.Best(pawn, items, t => allowed(t) && !Fuel.WorsensMood(pawn, t));
            }
            // There are no stands in a caravan, so unpleasant food will do as well.
            food = food ?? Fuel.Best(pawn, items, allowed);
            // The Ingested patch adds the charge.
            food?.Ingested(pawn, 1f);
        }
    }
}
