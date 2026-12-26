using HarmonyLib;
using RimWorld;
using Verse;
using VREAndroids;

namespace VREAndroidsRecharge
{
    // While the archotech charge lasts, the reactor is always full.
    [HarmonyPatch(typeof(Hediff_AndroidReactor), "TickInterval")]
    public static class Archotech_EternalCharge_Patch
    {
        // Lower priority than the drain calculation, but higher than automatic battery use.
        [HarmonyPriority(Priority.LowerThanNormal)]
        public static void Postfix(Hediff_AndroidReactor __instance, int delta)
        {
            Pawn pawn = __instance.pawn;
            if (!pawn.IsHashIntervalTick(Hediff_AndroidReactor.AndroidReactorTickRate, delta))
            {
                return;
            }
            HediffDef def = DefDatabase<HediffDef>.GetNamedSilentFail("VREAC_EternalCharge");
            if (def != null && pawn.health.hediffSet.GetFirstHediffOfDef(def, false) != null)
            {
                __instance.Energy = 1f;
            }
        }
    }

    // Quest reward: one or two archotech batteries are sometimes added to the items.
    [HarmonyPatch(typeof(Reward_Items), "InitFromValue")]
    public static class Archotech_QuestReward_Patch
    {
        // Chance per item reward (0.05 = 5%).
        private const float Chance = 0.05f;

        public static void Postfix(Reward_Items __instance, ref float valueActuallyUsed)
        {
            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail("VREAC_BatteryArchotech");
            if (def == null || !Rand.Chance(Chance))
            {
                return;
            }
            Thing battery = ThingMaker.MakeThing(def, null);
            battery.stackCount = Rand.RangeInclusive(1, 2);
            __instance.items.Add(battery);
            valueActuallyUsed += battery.MarketValue * battery.stackCount;
        }
    }
}
