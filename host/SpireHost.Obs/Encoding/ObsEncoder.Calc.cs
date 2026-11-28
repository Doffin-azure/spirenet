using System;
using System.Collections.Generic;
using System.Numerics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.ValueProps;
using SpireHost.Engine;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs.Encoding;

/// <summary>
/// The calc trailer tables TURN / FOE / ROUTE (notes/calc/contract.md; RESET flag CALC): turn-end forecast of the acting
/// seat (or each active seat in co-op), per-enemy kill sums, per-reachable-node route summary.
///
/// Every number is a pure function of the rows this encoder has just staged (the v1 tables: GLOBAL, SEATS, CREATURES,
/// POWERS, INTENTS, RELICS, CARDS + their staged VARS, MAP_NODES, MAP_EDGES) plus fixed rule knowledge and public combat
/// history / card properties. Nothing of the game is written, no RNG, pile order or hidden state is read.
/// </summary>
public sealed partial class ObsEncoder
{
    // ---- vocab ids, resolved once (a missing name throws for required ids) ----
    private bool _calcReady;
    private int _cPlating, _cConstrict, _cBuffer, _cIntangible, _cHardenedShell, _cSlippery, _cSkittish;
    private int _cAccuracy, _cStrength, _cPhantomBlades;
    private int _cVoidForm, _cFreeCard, _cFreeAttack, _cFreeSkill, _cFreePower, _cVeilpiercer, _cEnsemble, _cCorruption;
    private int _cRinging, _cSloth, _cEncore, _cSmoggy, _cHailstorm, _cMagicBomb, _cDemise, _cDoom, _cInsatiableDominion;
    private int _cHardToKill, _cCurlUp, _cAdaptable, _cReattach, _cIllusion, _cDieForYou;
    private int _cOrichalcum, _cFakeOrichalcum, _cCloakClasp, _cRippleBasin, _cGoldPlatedCables;
    private int _cTungstenRod, _cBeatingRemnant, _cBrilliantScarf, _cVelvetChoker;
    private int _cFrostOrb, _cLightningOrb, _cGlassOrb;
    private int _cNormality, _cRegret, _cAdroit;
    private int _cDamage, _cCalcDamage, _cOstyDamage, _cCalcShivs, _cHitCount, _cCalcHits, _cBlock, _cCalcBlock, _cHpLoss, _cAmount;
    private int _cHidden, _cUnknownIntent, _cHealIntent, _cPlayerSide, _cRelicActive;
    private int _cRest, _cShop, _cElite, _cMonster, _cUnknownNode;
    private int _cOrichalcumBlock, _cFakeOrichalcumBlock, _cCloakClaspBlock, _cRippleBasinBlock, _cBeatingRemnantCap;

    private int CalcId(string cat, string name)
    {
        if (!_v[cat].Index.TryGetValue(name, out int id))
        {
            throw new InvalidOperationException($"calc: vocab {cat} has no entry {name}");
        }
        return id;
    }

    private int CalcOptId(string cat, string name) => _v[cat].Index.TryGetValue(name, out int id) ? id : -1;

    private void CalcResolve()
    {
        _cPlating = CalcId("power", "PLATING_POWER");
        _cConstrict = CalcId("power", "CONSTRICT_POWER");
        _cBuffer = CalcId("power", "BUFFER_POWER");
        _cIntangible = CalcId("power", "INTANGIBLE_POWER");
        _cHardenedShell = CalcId("power", "HARDENED_SHELL_POWER");
        _cSlippery = CalcId("power", "SLIPPERY_POWER");
        _cSkittish = CalcId("power", "SKITTISH_POWER");
        _cAccuracy = CalcOptId("power", "ACCURACY_POWER");
        _cStrength = CalcOptId("power", "STRENGTH_POWER");
        _cPhantomBlades = CalcOptId("power", "PHANTOM_BLADES_POWER");
        _cVoidForm = CalcOptId("power", "VOID_FORM_POWER");
        _cFreeCard = CalcOptId("power", "FREE_CARD_POWER");
        _cFreeAttack = CalcOptId("power", "FREE_ATTACK_POWER");
        _cFreeSkill = CalcOptId("power", "FREE_SKILL_POWER");
        _cFreePower = CalcOptId("power", "FREE_POWER_POWER");
        _cVeilpiercer = CalcOptId("power", "VEILPIERCER_POWER");
        _cEnsemble = CalcOptId("power", "ENSEMBLE_POWER");
        _cCorruption = CalcOptId("power", "CORRUPTION_POWER");
        _cRinging = CalcOptId("power", "RINGING_POWER");
        _cSloth = CalcOptId("power", "SLOTH_POWER");
        _cEncore = CalcOptId("power", "ENCORE_POWER");
        _cSmoggy = CalcOptId("power", "SMOGGY_POWER");
        _cHailstorm = CalcOptId("power", "HAILSTORM_POWER");
        _cMagicBomb = CalcOptId("power", "MAGIC_BOMB_POWER");
        _cDemise = CalcOptId("power", "DEMISE_POWER");
        _cDoom = CalcOptId("power", "DOOM_POWER");
        _cInsatiableDominion = CalcOptId("power", "INSATIABLE_DOMINION_POWER");
        _cHardToKill = CalcOptId("power", "HARD_TO_KILL_POWER");
        _cCurlUp = CalcOptId("power", "CURL_UP_POWER");
        _cAdaptable = CalcOptId("power", "ADAPTABLE_POWER");
        _cReattach = CalcOptId("power", "REATTACH_POWER");
        _cIllusion = CalcOptId("power", "ILLUSION_POWER");
        _cDieForYou = CalcOptId("power", "DIE_FOR_YOU_POWER");
        _cOrichalcum = CalcId("relic", "ORICHALCUM");
        _cFakeOrichalcum = CalcOptId("relic", "FAKE_ORICHALCUM");
        _cCloakClasp = CalcOptId("relic", "CLOAK_CLASP");
        _cRippleBasin = CalcOptId("relic", "RIPPLE_BASIN");
        _cGoldPlatedCables = CalcOptId("relic", "GOLD_PLATED_CABLES");
        _cTungstenRod = CalcId("relic", "TUNGSTEN_ROD");
        _cBeatingRemnant = CalcId("relic", "BEATING_REMNANT");
        _cBrilliantScarf = CalcOptId("relic", "BRILLIANT_SCARF");
        _cVelvetChoker = CalcOptId("relic", "VELVET_CHOKER");
        _cFrostOrb = CalcOptId("orb", "FROST_ORB");
        _cLightningOrb = CalcOptId("orb", "LIGHTNING_ORB");
        _cGlassOrb = CalcOptId("orb", "GLASS_ORB");
        _cNormality = CalcOptId("card", "NORMALITY");
        _cRegret = CalcOptId("card", "REGRET");
        _cAdroit = CalcOptId("enchantment", "ADROIT");
        _cDamage = CalcId("var_name", "Damage");
        _cCalcDamage = CalcId("var_name", "CalculatedDamage");
        _cOstyDamage = CalcId("var_name", "OstyDamage");
        _cCalcShivs = CalcId("var_name", "CalculatedShivs");
        _cHitCount = CalcId("var_name", "HitCount");
        _cCalcHits = CalcId("var_name", "CalculatedHits");
        _cBlock = CalcId("var_name", "Block");
        _cCalcBlock = CalcId("var_name", "CalculatedBlock");
        _cHpLoss = CalcId("var_name", "HpLoss");
        _cAmount = CalcOptId("var_name", Templates.PowerAmount);
        _cHidden = CalcId(Ev.IntentType, "Hidden");
        _cUnknownIntent = CalcId(Ev.IntentType, "Unknown");
        _cHealIntent = CalcOptId(Ev.IntentType, "Heal");
        _cPlayerSide = CalcId(Ev.CombatSide, "Player");
        _cRelicActive = CalcOptId(Ev.RelicStatus, "Active");
        _cRest = CalcId(Ev.MapPointType, "RestSite");
        _cShop = CalcId(Ev.MapPointType, "Shop");
        _cElite = CalcId(Ev.MapPointType, "Elite");
        _cMonster = CalcId(Ev.MapPointType, "Monster");
        _cUnknownNode = CalcId(Ev.MapPointType, "Unknown");
        _cOrichalcumBlock = (int)ModelDb.Relic<Orichalcum>().DynamicVars.Block.BaseValue;
        _cFakeOrichalcumBlock = (int)ModelDb.Relic<FakeOrichalcum>().DynamicVars.Block.BaseValue;
        _cCloakClaspBlock = (int)ModelDb.Relic<CloakClasp>().DynamicVars.Block.BaseValue;
        _cRippleBasinBlock = (int)ModelDb.Relic<RippleBasin>().DynamicVars.Block.BaseValue;
        _cBeatingRemnantCap = (int)ModelDb.Relic<BeatingRemnant>().DynamicVars["MaxHpLoss"].BaseValue;
        _calcReady = true;
    }

    /// <summary>Stages the three calc tables of this frame (called by Finish when Options.Calc, before Build).</summary>
    private void EncodeCalc()
    {
        if (!_calcReady)
        {
            CalcResolve();
        }
        CalcCombat();
        if (HostProfile.On)
        {
            HostProfile.EncLap(ProfileCalc);
        }
        if (_w.Count(T.MapNodes) > 0)
        {
            CalcRoute();
        }
        if (HostProfile.On)
        {
            HostProfile.EncLap(ProfileCalcRoute);
        }
    }

    private static int CalcCheck(int value, int lo, string what)
    {
        if (value < lo)
        {
            throw new InvalidOperationException($"calc: {what} = {value} < {lo}");
        }
        return value;
    }

    // =====================================================================================================
    //  TURN + FOE (contract 1.1-1.6)
    // =====================================================================================================

    private const int FreeBitAnyBoth = 1 << 0;  // VoidForm, BrilliantScarf (energy + star)
    private const int FreeBitAnyEng = 1 << 1;   // FreeCard, Ensemble (energy only)
    private const int FreeBitAttack = 1 << 2;   // FreeAttack (energy only)
    private const int FreeBitSkill = 1 << 3;    // FreeSkill (energy only)
    private const int FreeBitPower = 1 << 4;    // FreePower (energy only)
    private const int FreeBitEthereal = 1 << 5; // Veilpiercer (energy only)

    private struct CalcLimits
    {
        public int MaxCards;
        public int MaxSkills;
        public int FreeAnyBoth;
        public int FreeAnyEng;
        public int FreeAtk;
        public int FreeSkl;
        public int FreePwr;
        public int FreeEth;
        public readonly bool HasFreeWaivers => (FreeAnyBoth | FreeAnyEng | FreeAtk | FreeSkl | FreePwr | FreeEth) != 0;
    }

    private enum CalcShivKind : byte
    {
        None = 0,
        HandShiv = 1,
        GenBase = 2,
        GenUpg = 3,
        GenInky = 4,
        GenUpgInky = 5,
        KnifeTrap = 6,
    }

    /// <summary>One candidate hand card (contract 1.4).</summary>
    private struct CalcCard
    {
        public int Row, Pos, Cost, Star;
        public int FreeMask;     // non-zero when currently 0-cost/discounted by a limited free-cost buff (Cost/Star hold fallback costs)
        public bool IsX;
        public bool IsStarX;
        public bool UsesArrow;
        public bool IsSkill;
        public bool IsAttack;
        public TargetType Tt;
        public int ReplayMult;   // 1 + Math.Max(0, CardC.ReplayCount)
        public int Block;        // block(c) * ReplayMult
        public int Hits;         // hits(c) (1 when no hit-count variable)
        public bool HasHits;     // a CalculatedHits / HitCount / CalculatedShivs row exists
        public int DmgVar;       // var id used for per(c, .): CalculatedDamage, Damage, OstyDamage, or -1
        public bool DmgAllowEnchant;
        public int DmgUntargeted;
        public CardModel? Model;
        public CalcShivKind ShivKind;
        public int GenShivs;     // generated Shivs fitting in hand (GenBase/GenUpg/GenInky); 0 otherwise
        public bool IsStormOfSteel;
        public int HandConsumed; // hand cards consumed if played before StormOfSteel (1 normally; 1 + discards for HiddenDaggers)
    }

    private struct CalcShivProtoCache
    {
        public bool HasBase, HasUpg, HasInky, HasUpgInky;
        public int BaseWithPb, BaseNoPb;
        public int UpgWithPb, UpgNoPb;
        public int InkyWithPb, InkyNoPb;
        public int UpgInkyWithPb, UpgInkyNoPb;
    }

    // Detached reusable Shiv models for per-enemy preview (never added to RunState / CombatState / any pile).
    private Shiv? _calcShivBase;
    private Shiv? _calcShivUpg;
    private Shiv? _calcShivInky;
    private Shiv? _calcShivUpgInky;

    private CalcCard[] _calcCards = new CalcCard[16];
    private readonly int[] _calcFoes = new int[SchemaX1.FoeMaxRows];
    private int[] _calcFoeOf = new int[64];
    private readonly int[] _calcVarIdx = new int[256];

    // hit-by-hit incoming simulation scratch
    private int[] _hitDmg = new int[64];
    private bool[] _hitPowered = new bool[64];
    private bool[] _hitUnblockable = new bool[64];

    // knapsack scratch (at most CalcMaxItems paying items)
    private readonly int[] _kCost = new int[SchemaX1.CalcMaxItems], _kStar = new int[SchemaX1.CalcMaxItems],
        _kVal = new int[SchemaX1.CalcMaxItems], _kArrow = new int[SchemaX1.CalcMaxItems],
        _kFreeMask = new int[SchemaX1.CalcMaxItems], _kPbBonus = new int[SchemaX1.CalcMaxItems],
        _kHandConsumed = new int[SchemaX1.CalcMaxItems], _kGenShivs = new int[SchemaX1.CalcMaxItems],
        _kGenShivDmg = new int[SchemaX1.CalcMaxItems];
    private readonly bool[] _kX = new bool[SchemaX1.CalcMaxItems], _kStarX = new bool[SchemaX1.CalcMaxItems],
        _kSkill = new bool[SchemaX1.CalcMaxItems], _kAttack = new bool[SchemaX1.CalcMaxItems],
        _kStorm = new bool[SchemaX1.CalcMaxItems];
    private readonly int[] _mCost = new int[1 << SchemaX1.CalcMaxItems], _mStar = new int[1 << SchemaX1.CalcMaxItems],
        _mVal = new int[1 << SchemaX1.CalcMaxItems], _mX = new int[1 << SchemaX1.CalcMaxItems],
        _mStarX = new int[1 << SchemaX1.CalcMaxItems], _mArrow = new int[1 << SchemaX1.CalcMaxItems],
        _mCards = new int[1 << SchemaX1.CalcMaxItems], _mSkills = new int[1 << SchemaX1.CalcMaxItems],
        _mPbBonus = new int[1 << SchemaX1.CalcMaxItems], _mHandConsumed = new int[1 << SchemaX1.CalcMaxItems],
        _mGenShivs = new int[1 << SchemaX1.CalcMaxItems], _mStorm = new int[1 << SchemaX1.CalcMaxItems];
    private readonly List<int> _paying = new List<int>(16);
    private readonly List<long> _payKeys = new List<long>(16);

    private void AddCalcHit(ref int nHits, int dmg, bool poweredAttack, bool unblockable)
    {
        if (dmg <= 0)
        {
            return;
        }
        if (nHits == _hitDmg.Length)
        {
            int next = _hitDmg.Length * 2;
            Array.Resize(ref _hitDmg, next);
            Array.Resize(ref _hitPowered, next);
            Array.Resize(ref _hitUnblockable, next);
        }
        _hitDmg[nHits] = dmg;
        _hitPowered[nHits] = poweredAttack;
        _hitUnblockable[nHits] = unblockable;
        nHits++;
    }

    /// <summary>
    /// Hit-by-hit damage mitigation matching STS2 CreatureCmd.cs:176-206 &amp; Hook.cs:1577-1597:
    /// 1) Block (unless unblockable), 2) Osty DieForYou (powered attacks only), 3) Intangible (cap to 1) ->
    /// TungstenRod (-1) -> BeatingRemnant (cap remaining turn loss), 4) Buffer (negates remaining &gt; 0 hit).
    /// </summary>
    private int CalcSimLoss(int nHits, int availBlock, int ostyHp, bool intangible, bool tungstenRod, int beatingRemCap, int buffers)
    {
        int curBlock = availBlock;
        int curOsty = ostyHp;
        int curBuffers = buffers;
        int curRemCap = beatingRemCap;
        int totalLoss = 0;
        for (int i = 0; i < nHits; i++)
        {
            int rem = _hitDmg[i];
            if (rem <= 0)
            {
                continue;
            }
            if (!_hitUnblockable[i])
            {
                int blk = Math.Min(curBlock, rem);
                curBlock -= blk;
                rem -= blk;
            }
            if (rem <= 0)
            {
                continue;
            }
            if (_hitPowered[i] && curOsty > 0)
            {
                int absorb = Math.Min(curOsty, rem);
                curOsty -= absorb;
                rem -= absorb;
                if (rem <= 0)
                {
                    continue;
                }
            }
            if (intangible && rem > 1)
            {
                rem = 1;
            }
            if (tungstenRod && rem > 0)
            {
                rem = Math.Max(0, rem - 1);
            }
            if (curRemCap != int.MaxValue && rem > curRemCap)
            {
                rem = curRemCap;
            }
            if (rem > 0 && curBuffers > 0)
            {
                curBuffers--;
                rem = 0;
            }
            if (rem > 0)
            {
                totalLoss += rem;
                if (curRemCap != int.MaxValue)
                {
                    curRemCap = Math.Max(0, curRemCap - rem);
                }
            }
        }
        return totalLoss;
    }

    private void CalcCombat()
    {
        int[] g = _w.Global;
        if (g[Gl.InCombat] != 1)
        {
            return;
        }
        int actingSeat = g[Gl.ActingSeat];
        int nSeats = _w.Count(T.Seats);
        Span<int> targetSeats = stackalloc int[SchemaX1.TurnMaxRows];
        int nTargetSeats = 0;
        if (actingSeat >= 0)
        {
            if (actingSeat < nSeats)
            {
                int p = _w.Get(T.Seats, actingSeat, SeatC.CreatureRow);
                if (p >= 0 && _w.Get(T.Creatures, p, CreatureC.Alive) == 1 && _w.Get(T.Seats, actingSeat, SeatC.PrivateVisible) == 1)
                {
                    targetSeats[nTargetSeats++] = actingSeat;
                }
            }
        }
        else
        {
            // Co-op simultaneous combat (acting_seat == -1): emit TURN for each active seat that can act (up to TurnMaxRows = 4)
            for (int s = 0; s < nSeats && nTargetSeats < SchemaX1.TurnMaxRows; s++)
            {
                int p = _w.Get(T.Seats, s, SeatC.CreatureRow);
                if (p >= 0 && _w.Get(T.Creatures, p, CreatureC.Alive) == 1
                    && _w.Get(T.Seats, s, SeatC.PrivateVisible) == 1
                    && _w.Get(T.Seats, s, SeatC.ReadyToEndTurn) == 0)
                {
                    targetSeats[nTargetSeats++] = s;
                }
            }
            if (nTargetSeats == 0)
            {
                for (int s = 0; s < nSeats && nTargetSeats < SchemaX1.TurnMaxRows; s++)
                {
                    int p = _w.Get(T.Seats, s, SeatC.CreatureRow);
                    if (p >= 0 && _w.Get(T.Creatures, p, CreatureC.Alive) == 1 && _w.Get(T.Seats, s, SeatC.PrivateVisible) == 1)
                    {
                        targetSeats[nTargetSeats++] = s;
                    }
                }
            }
        }
        if (nTargetSeats == 0)
        {
            return;
        }

        int nCr = _w.Count(T.Creatures);
        if (_calcFoeOf.Length < nCr)
        {
            _calcFoeOf = new int[Math.Max(nCr, _calcFoeOf.Length * 2)];
        }
        // ---- FOE rows: living enemies in CREATURES row order ----
        int nFoe = 0, nHittable = 0;
        for (int r = 0; r < nCr; r++)
        {
            _calcFoeOf[r] = -1;
            int kind = _w.Get(T.Creatures, r, CreatureC.Kind);
            bool alive = _w.Get(T.Creatures, r, CreatureC.Alive) == 1;
            if (kind == CreatureKind.Enemy && alive)
            {
                if (nFoe == SchemaX1.FoeMaxRows)
                {
                    throw new InvalidOperationException("calc: more than " + SchemaX1.FoeMaxRows + " living enemies");
                }
                _calcFoeOf[r] = nFoe;
                _calcFoes[nFoe++] = r;
                if (_w.Get(T.Creatures, r, CreatureC.Hittable) == 1)
                {
                    nHittable++;
                }
            }
        }

        // ---- enemy powers & heal intents (shared across seats) ----
        Span<bool> guarded = stackalloc bool[SchemaX1.FoeMaxRows];
        Span<bool> foeReattach = stackalloc bool[SchemaX1.FoeMaxRows];
        Span<bool> foeHeals = stackalloc bool[SchemaX1.FoeMaxRows];
        Span<int> hardenedShellRem = stackalloc int[SchemaX1.FoeMaxRows];
        Span<int> doomAmt = stackalloc int[SchemaX1.FoeMaxRows];
        guarded.Clear();
        foeReattach.Clear();
        foeHeals.Clear();
        doomAmt.Clear();
        for (int f = 0; f < nFoe; f++)
        {
            hardenedShellRem[f] = int.MaxValue;
        }
        int reattachAliveCount = 0;
        int nPw = _w.Count(T.Powers);
        int allyCount = _cs!._allies.Count;
        for (int i = 0; i < nPw; i++)
        {
            int owner = _w.Get(T.Powers, i, PowerC.OwnerRow);
            int f = _calcFoeOf[owner];
            if (f < 0)
            {
                continue;
            }
            int id = _w.Get(T.Powers, i, PowerC.PowerId);
            if (id == _cHardenedShell)
            {
                guarded[f] = true;
                int rem = Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                if (rem < hardenedShellRem[f])
                {
                    hardenedShellRem[f] = rem;
                }
            }
            else if (id == _cSlippery || id == _cBuffer || id == _cIntangible
                     || (id == _cHardToKill && _cHardToKill > 0)
                     || (id == _cCurlUp && _cCurlUp > 0)
                     || (id == _cAdaptable && _cAdaptable > 0)
                     || (id == _cIllusion && _cIllusion > 0))
            {
                guarded[f] = true;
            }
            else if (id == _cSkittish)
            {
                int ei = owner - allyCount;
                SkittishPower? sk = ei >= 0 && ei < _cs._enemies.Count ? _cs._enemies[ei].GetPower<SkittishPower>() : null;
                if (sk == null || !sk.HasGainedBlockThisTurn)
                {
                    guarded[f] = true;
                }
            }
            else if (id == _cReattach && _cReattach > 0)
            {
                if (!foeReattach[f])
                {
                    foeReattach[f] = true;
                    reattachAliveCount++;
                }
            }
            else if (id == _cDoom && _cDoom > 0)
            {
                doomAmt[f] += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
            }
        }
        if (reattachAliveCount >= 2)
        {
            for (int f = 0; f < nFoe; f++)
            {
                if (foeReattach[f])
                {
                    guarded[f] = true;
                }
            }
        }
        int nIt = _w.Count(T.Intents);
        if (_cHealIntent > 0)
        {
            for (int i = 0; i < nIt; i++)
            {
                int f = _calcFoeOf[_w.Get(T.Intents, i, IntentC.OwnerRow)];
                if (f >= 0 && _w.Get(T.Intents, i, IntentC.IntentType) == _cHealIntent)
                {
                    foeHeals[f] = true;
                }
            }
        }

        for (int si = 0; si < nTargetSeats; si++)
        {
            CalcCombatSeat(targetSeats[si], emitFoe: si == 0, nCr, nFoe, nHittable, guarded, hardenedShellRem, doomAmt, foeHeals);
        }
    }

    private void CalcCombatSeat(int s, bool emitFoe, int nCr, int nFoe, int nHittable,
        ReadOnlySpan<bool> guarded, ReadOnlySpan<int> hardenedShellRem, ReadOnlySpan<int> doomAmt, ReadOnlySpan<bool> foeHeals)
    {
        int[] g = _w.Global;
        int p = _w.Get(T.Seats, s, SeatC.CreatureRow);
        Player player = _run.Players[s];
        PlayerCombatState? pcs = player.PlayerCombatState;
        if (pcs == null)
        {
            return;
        }
        bool playerSide = g[Gl.CombatSide] == _cPlayerSide;
        int cardsPlayedTurn = Math.Max(0, _w.Get(T.Seats, s, SeatC.CardsPlayedTurn));
        int attacksPlayedTurn = Math.Max(0, _w.Get(T.Seats, s, SeatC.AttacksPlayedTurn));
        int skillsPlayedTurn = Math.Max(0, _w.Get(T.Seats, s, SeatC.SkillsPlayedTurn));

        // ---- pets (Osty / DieForYou) ----
        bool pet = false;
        int ostyHp = 0;
        for (int r = 0; r < nCr; r++)
        {
            if (_w.Get(T.Creatures, r, CreatureC.Kind) == CreatureKind.Pet
                && _w.Get(T.Creatures, r, CreatureC.Alive) == 1
                && _w.Get(T.Creatures, r, CreatureC.Seat) == s)
            {
                pet = true;
                int pOff = _w.Get(T.Creatures, r, CreatureC.PowerOff);
                int pCnt = _w.Get(T.Creatures, r, CreatureC.PowerCnt);
                bool hasDieForYou = false;
                if (_cDieForYou > 0 && pOff >= 0)
                {
                    for (int k = 0; k < pCnt; k++)
                    {
                        if (_w.Get(T.Powers, pOff + k, PowerC.PowerId) == _cDieForYou)
                        {
                            hasDieForYou = true;
                            break;
                        }
                    }
                }
                if (hasDieForYou)
                {
                    int php = _w.Get(T.Creatures, r, CreatureC.Hp);
                    if (php > 0)
                    {
                        ostyHp += php;
                    }
                }
            }
        }

        // ---- powers of P (and teammate EnsemblePower) ----
        int plating = 0, constrict = 0, nPlating = 0, nConstrict = 0;
        int accuracy = 0, strength = 0, phantomBlades = 0;
        int buffers = 0;
        bool intangible = false, corruption = false;
        int hailstormAmt = 0, demiseAmt = 0, magicBombTotal = 0, insatiableAmt = 0;
        CalcLimits limits = new CalcLimits { MaxCards = int.MaxValue, MaxSkills = int.MaxValue };
        int nHits = 0;

        int nPw = _w.Count(T.Powers);
        for (int i = 0; i < nPw; i++)
        {
            int owner = _w.Get(T.Powers, i, PowerC.OwnerRow);
            int id = _w.Get(T.Powers, i, PowerC.PowerId);
            if (owner == p)
            {
                if (id == _cPlating)
                {
                    plating = _w.Get(T.Powers, i, PowerC.Amount);
                    nPlating++;
                }
                else if (id == _cConstrict)
                {
                    constrict = _w.Get(T.Powers, i, PowerC.Amount);
                    nConstrict++;
                }
                else if (id == _cBuffer)
                {
                    buffers += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cIntangible)
                {
                    intangible = true;
                }
                else if (id == _cAccuracy && _cAccuracy > 0)
                {
                    accuracy += _w.Get(T.Powers, i, PowerC.Amount);
                }
                else if (id == _cStrength && _cStrength > 0)
                {
                    strength += _w.Get(T.Powers, i, PowerC.Amount);
                }
                else if (id == _cPhantomBlades && _cPhantomBlades > 0)
                {
                    phantomBlades += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cCorruption && _cCorruption > 0)
                {
                    corruption = true;
                }
                else if (id == _cVoidForm && _cVoidForm > 0)
                {
                    int vfAmt = Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                    VoidFormPower? vf = player.Creature.GetPower<VoidFormPower>();
                    IReadOnlyList<CardModel> hCards = pcs.Hand.Cards;
                    if (vf != null && vfAmt > 0 && hCards.Count > 0 && vf.TryModifyEnergyCostInCombatLate(hCards[0], 99m, out _))
                    {
                        limits.FreeAnyBoth += Math.Max(1, vfAmt - cardsPlayedTurn);
                    }
                }
                else if (id == _cFreeCard && _cFreeCard > 0)
                {
                    limits.FreeAnyEng += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cFreeAttack && _cFreeAttack > 0)
                {
                    limits.FreeAtk += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cFreeSkill && _cFreeSkill > 0)
                {
                    limits.FreeSkl += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cFreePower && _cFreePower > 0)
                {
                    limits.FreePwr += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cVeilpiercer && _cVeilpiercer > 0)
                {
                    limits.FreeEth += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cRinging && _cRinging > 0)
                {
                    limits.MaxCards = Math.Min(limits.MaxCards, Math.Max(0, 1 - cardsPlayedTurn));
                }
                else if (id == _cSloth && _cSloth > 0)
                {
                    int slothPlayed = Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                    int pnv = _w.CollectVarsOf(T.Powers, i, _calcVarIdx);
                    int slothLim = (_cAmount > 0 && CalcVar(pnv, _cAmount, -1, out int sl) && sl > 0) ? sl : 3;
                    limits.MaxCards = Math.Min(limits.MaxCards, Math.Max(0, slothLim - slothPlayed));
                }
                else if (id == _cEncore && _cEncore > 0)
                {
                    limits.MaxCards = Math.Min(limits.MaxCards, Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount)));
                }
                else if (id == _cSmoggy && _cSmoggy > 0)
                {
                    limits.MaxSkills = Math.Min(limits.MaxSkills, skillsPlayedTurn == 0 ? 1 : 0);
                }
                else if (id == _cHailstorm && _cHailstorm > 0)
                {
                    hailstormAmt += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                }
                else if (id == _cMagicBomb && _cMagicBomb > 0)
                {
                    int applierRow = _w.Get(T.Powers, i, PowerC.ApplierRow);
                    if (applierRow >= 0 && _w.Get(T.Creatures, applierRow, CreatureC.Alive) == 1)
                    {
                        int amt = Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                        if (amt > 0)
                        {
                            magicBombTotal += amt;
                            if (playerSide)
                            {
                                AddCalcHit(ref nHits, amt, poweredAttack: false, unblockable: false);
                            }
                        }
                    }
                }
                else if (id == _cDemise && _cDemise > 0)
                {
                    int amt = Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                    if (amt > 0)
                    {
                        demiseAmt += amt;
                        if (playerSide)
                        {
                            AddCalcHit(ref nHits, amt, poweredAttack: false, unblockable: true);
                        }
                    }
                }
                else if (id == _cInsatiableDominion && _cInsatiableDominion > 0)
                {
                    int pnv = _w.CollectVarsOf(T.Powers, i, _calcVarIdx);
                    int dmg = CalcVar(pnv, _cDamage, -1, out int shownDmg)
                        ? shownDmg
                        : Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
                    if (dmg > 0)
                    {
                        insatiableAmt += dmg;
                    }
                }
            }
            else if (id == _cEnsemble && _cEnsemble > 0
                     && _w.Get(T.Creatures, owner, CreatureC.Kind) == CreatureKind.Player
                     && _w.Get(T.Creatures, owner, CreatureC.Alive) == 1)
            {
                limits.FreeAnyEng += Math.Max(0, _w.Get(T.Powers, i, PowerC.Amount));
            }
        }
        if (nPlating > 1 || nConstrict > 1)
        {
            throw new InvalidOperationException($"calc: player has {nPlating} PLATING / {nConstrict} CONSTRICT power rows");
        }

        // ---- relics of seat s ----
        bool orichalcum = false, fakeOrichalcum = false, cloakClasp = false, rippleBasin = false, goldPlatedCables = false;
        bool tungstenRod = false, beatingRemnant = false;
        int nRel = _w.Count(T.Relics);
        for (int i = 0; i < nRel; i++)
        {
            if (_w.Get(T.Relics, i, RelicC.Seat) != s || _w.Get(T.Relics, i, RelicC.Zone) != ItemZone.Owned)
            {
                continue;
            }
            int id = _w.Get(T.Relics, i, RelicC.RelicId);
            if (id == _cOrichalcum)
            {
                orichalcum = true;
            }
            else if (id == _cFakeOrichalcum && _cFakeOrichalcum > 0)
            {
                fakeOrichalcum = true;
            }
            else if (id == _cCloakClasp && _cCloakClasp > 0)
            {
                cloakClasp = true;
            }
            else if (id == _cRippleBasin && _cRippleBasin > 0)
            {
                rippleBasin = true;
            }
            else if (id == _cGoldPlatedCables && _cGoldPlatedCables > 0)
            {
                goldPlatedCables = true;
            }
            else if (id == _cTungstenRod)
            {
                tungstenRod = true;
            }
            else if (id == _cBeatingRemnant)
            {
                beatingRemnant = true;
            }
            else if (id == _cBrilliantScarf && _cBrilliantScarf > 0 && _cRelicActive > 0
                     && _w.Get(T.Relics, i, RelicC.Status) == _cRelicActive)
            {
                limits.FreeAnyBoth += 1;
            }
            else if (id == _cVelvetChoker && _cVelvetChoker > 0)
            {
                int counter = Math.Max(0, _w.Get(T.Relics, i, RelicC.Counter));
                limits.MaxCards = Math.Min(limits.MaxCards, Math.Max(0, 6 - counter));
            }
        }
        bool reduced = pet || buffers > 0 || intangible || tungstenRod || beatingRemnant;
        int beatingRemCap = int.MaxValue;
        if (beatingRemnant)
        {
            int dmgTakenThisRound = 0;
            int round = _cs!.RoundNumber;
            Creature pc = player.Creature;
            List<CombatHistoryEntry> entries = CombatManager.Instance.History._entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is DamageReceivedEntry de && de.RoundNumber == round && de.Receiver == pc)
                {
                    dmgTakenThisRound += de.Result.UnblockedDamage;
                }
            }
            beatingRemCap = Math.Max(0, _cBeatingRemnantCap - dmgTakenThisRound);
        }

        int hp = CalcCheck(_w.Get(T.Creatures, p, CreatureC.Hp), 1, "TURN.HP");
        int block = CalcCheck(_w.Get(T.Creatures, p, CreatureC.Block), 0, "TURN.BLOCK");

        // ---- Defect Orbs passive block (Frost) & passive dmg (Lightning, Glass + GoldPlatedCables) ----
        int frostBlock = 0, frostCount = 0, lightningPassive = 0, glassPassive = 0;
        if (playerSide)
        {
            int nOrbs = _w.Count(T.Orbs);
            for (int i = 0; i < nOrbs; i++)
            {
                if (_w.Get(T.Orbs, i, OrbC.Seat) != s)
                {
                    continue;
                }
                int oid = _w.Get(T.Orbs, i, OrbC.OrbId);
                int pas = Math.Max(_w.Get(T.Orbs, i, OrbC.Passive), 0);
                bool front = goldPlatedCables && _w.Get(T.Orbs, i, OrbC.Pos) == 0;
                if (oid == _cFrostOrb && _cFrostOrb > 0)
                {
                    frostCount++;
                    frostBlock += pas + (front ? pas : 0);
                }
                else if (oid == _cLightningOrb && _cLightningOrb > 0)
                {
                    lightningPassive += pas + (front ? pas : 0);
                }
                else if (oid == _cGlassOrb && _cGlassOrb > 0)
                {
                    // GlassOrb.Passive decrements its base passive value by 1 after the first trigger.
                    glassPassive += pas + (front ? Math.Max(0, pas - 1) : 0);
                }
            }
        }
        int aoePassive = playerSide ? glassPassive + (frostCount >= 1 ? hailstormAmt : 0) : 0;

        // ---- hand: turn-end cards (1.3), Normality cap, and knapsack candidates (1.4) ----
        int pbLiveAmt = 0;
        if (phantomBlades > 0)
        {
            bool shivPlayedThisTurn = false;
            List<CombatHistoryEntry> entries = CombatManager.Instance.History._entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is CardPlayFinishedEntry f
                    && f.HappenedThisTurn(_cs!)
                    && f.CardPlay.Player == player
                    && HasShivTag(f.CardPlay.Card))
                {
                    shivPlayedThisTurn = true;
                    break;
                }
            }
            if (!shivPlayedThisTurn)
            {
                pbLiveAmt = phantomBlades;
            }
        }
        IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
        int handCount = hand.Count;
        int freeSlotsBase = Math.Max(0, CardPile.MaxCardsInHand - (handCount - 1));
        bool hasAnyShivCand = false;
        int energy = CalcCheck(_w.Get(T.Seats, s, SeatC.Energy), 0, "SEATS.ENERGY");
        int stars = Math.Max(_w.Get(T.Seats, s, SeatC.Stars), 0);
        int arrows = Math.Max(_w.Get(T.Seats, s, SeatC.ArrowsAvailable), 0);
        int melodyBits = _w.Get(T.Seats, s, SeatC.MelodyBits);
        int endDmg = 0, endLoss = 0;
        int nCand = 0;
        int nCards = _w.Count(T.Cards);
        for (int r = 0; r < nCards; r++)
        {
            if (_w.Get(T.Cards, r, CardC.Zone) != Zone.Hand || _w.Get(T.Cards, r, CardC.Seat) != s)
            {
                continue;
            }
            int pos = _w.Get(T.Cards, r, CardC.Pos);
            CardModel card = hand[pos];
            if (!_cardRow.TryGetValue(card, out int mapped) || mapped != r)
            {
                throw new InvalidOperationException($"calc: HAND row {r} (pos {pos}) is not the row of hand card {card.Id.Entry}");
            }
            int cardId = _w.Get(T.Cards, r, CardC.CardId);
            if (_cNormality > 0 && cardId == _cNormality)
            {
                limits.MaxCards = Math.Min(limits.MaxCards, Math.Max(0, 3 - cardsPlayedTurn));
            }
            int nv = _w.CollectVarsOf(T.Cards, r, _calcVarIdx);
            if (playerSide && card.HasTurnEndInHandEffect)
            {
                if (CalcVar(nv, _cDamage, -1, out int d))
                {
                    endDmg += d;
                    AddCalcHit(ref nHits, d, poweredAttack: false, unblockable: false);
                }
                if (CalcVar(nv, _cHpLoss, -1, out int l))
                {
                    endLoss += l;
                    AddCalcHit(ref nHits, l, poweredAttack: false, unblockable: true);
                }
                if (_cRegret > 0 && cardId == _cRegret)
                {
                    int regLoss = hand.Count;
                    endLoss += regLoss;
                    AddCalcHit(ref nHits, regLoss, poweredAttack: false, unblockable: true);
                }
            }
            int cf = _w.Get(T.Cards, r, CardC.CostFlags);
            if ((_w.Get(T.Cards, r, CardC.HandFlags) & HandFlag.CanPlay) == 0)
            {
                continue;
            }
            if (nCand == _calcCards.Length)
            {
                Array.Resize(ref _calcCards, nCand * 2);
            }
            ref CalcCard c = ref _calcCards[nCand++];
            c.Row = r;
            c.Pos = pos;
            c.IsX = (cf & CostFlag.CostsX) != 0;
            c.IsStarX = (cf & CostFlag.StarX) != 0;
            bool usesArrow = false;
            foreach (CardTag tag in card.Tags)
            {
                if (tag == CardTag.Shoot)
                {
                    usesArrow = true;
                    break;
                }
            }
            c.UsesArrow = usesArrow;
            c.IsSkill = card.Type == CardType.Skill;
            c.IsAttack = card.Type == CardType.Attack;
            int curCost = CalcCheck(_w.Get(T.Cards, r, CardC.EnergyCost), 0, "CARDS.ENERGY_COST of a playable card");
            int curStar = c.IsStarX ? 0 : Math.Max(_w.Get(T.Cards, r, CardC.StarCost), 0);
            c.FreeMask = 0;
            if (limits.HasFreeWaivers && !c.IsX && !c.IsStarX)
            {
                int localEnergy = Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.Local));
                if (corruption && c.IsSkill)
                {
                    localEnergy = 0;
                }
                int baseStar = Math.Max(0, card.CurrentStarCost);
                int fm = 0;
                if (localEnergy > curCost || baseStar > curStar)
                {
                    if (limits.FreeAnyBoth > 0)
                    {
                        fm |= FreeBitAnyBoth;
                    }
                    if (localEnergy > curCost)
                    {
                        if (limits.FreeAnyEng > 0)
                        {
                            fm |= FreeBitAnyEng;
                        }
                        if (limits.FreeAtk > 0 && card.Type == CardType.Attack)
                        {
                            fm |= FreeBitAttack;
                        }
                        if (limits.FreeSkl > 0 && card.Type == CardType.Skill)
                        {
                            fm |= FreeBitSkill;
                        }
                        if (limits.FreePwr > 0 && card.Type == CardType.Power)
                        {
                            fm |= FreeBitPower;
                        }
                        if (limits.FreeEth > 0 && card.Keywords.Contains(CardKeyword.Ethereal))
                        {
                            fm |= FreeBitEthereal;
                        }
                    }
                }
                if (fm != 0)
                {
                    c.FreeMask = fm;
                    c.Cost = Math.Max(curCost, localEnergy);
                    c.Star = Math.Max(curStar, baseStar);
                }
                else
                {
                    c.Cost = curCost;
                    c.Star = curStar;
                }
            }
            else
            {
                c.Cost = curCost;
                c.Star = curStar;
            }
            c.Tt = card.TargetType;
            int replayMult = 1 + Math.Max(0, _w.Get(T.Cards, r, CardC.ReplayCount));
            c.ReplayMult = replayMult;
            c.Block = 0;
            if (!c.IsX && !c.IsStarX && c.Tt is not (TargetType.AnyAlly or TargetType.AllAllies or TargetType.AnyPlayer))
            {
                int blk = 0;
                if (CalcVar(nv, _cCalcBlock, -1, out int b) || CalcVar(nv, _cBlock, -1, out b))
                {
                    blk = Math.Max(b, 0);
                    if (_cAdroit > 0 && _w.Get(T.Cards, r, CardC.EnchantId) == _cAdroit)
                    {
                        int ea = _w.Get(T.Cards, r, CardC.EnchantAmount);
                        if (ea > 0)
                        {
                            blk += ea;
                        }
                    }
                }
                else if (CalcVar(nv, _cBlock, -1, out b, allowEnchant: true))
                {
                    blk = Math.Max(b, 0);
                }
                c.Block = blk * replayMult;
            }
            c.HasHits = CalcVar(nv, _cCalcHits, -1, out int h) || CalcVar(nv, _cHitCount, -1, out h);
            if (!c.HasHits && TryReadUnprintedHits(card, out h))
            {
                c.HasHits = true;
            }
            else if (!c.HasHits && card is WahBlast)
            {
                // WahBlast.cs: hitCount = HitsTwice ? 2 : 1, where HitsTwice = PlayedChoThisTurn || PlayedKiThisTurn.
                // SEATS.MELODY_BITS packs Wah=1, Cho=2, Ki=4 for FOOL (ObsEncoder.Combat.cs:32-52).
                bool hitsTwice = (melodyBits & 6) != 0
                    || (melodyBits == 0 && player.Character.Id.Entry != "FOOL"
                        && (MelodyCmd.PlayedChoThisTurn(player) || MelodyCmd.PlayedKiThisTurn(player)));
                h = hitsTwice ? 2 : 1;
                if (hitsTwice && card.CombatState != null && card.Owner != null)
                {
                    h = (int)Hook.ModifyAttackHitCount(card.CombatState, DamageCmd.Attack(0m).FromCard(card, null), h);
                }
                c.HasHits = true;
            }
            c.Hits = c.HasHits ? Math.Max(h, 0) : 1;
            c.DmgAllowEnchant = false;
            if (CalcVar(nv, _cCalcDamage, -1, out int du))
            {
                c.DmgVar = _cCalcDamage;
            }
            else if (CalcVar(nv, _cDamage, -1, out du))
            {
                c.DmgVar = _cDamage;
            }
            else if (_cOstyDamage > 0 && CalcVar(nv, _cOstyDamage, -1, out du))
            {
                c.DmgVar = _cOstyDamage;
            }
            else if (card is KnifeTrap)
            {
                c.DmgVar = -1;
                du = 0;
            }
            else if (_cCalcShivs > 0 && CalcVar(nv, _cCalcShivs, -1, out int shivs) && shivs > 0)
            {
                c.HasHits = true;
                c.Hits = shivs;
                c.DmgVar = -1;
                int shivBase = _w.Get(T.Cards, r, CardC.UpgradeLevel) > 0 ? 6 : 4;
                du = Math.Max(shivBase + accuracy + strength, 0);
            }
            else if (c.Tt is TargetType.AnyEnemy or TargetType.AllEnemies or TargetType.RandomEnemy
                     && CalcVar(nv, _cDamage, -1, out du, allowEnchant: true))
            {
                c.DmgVar = _cDamage;
                c.DmgAllowEnchant = true;
            }
            else
            {
                c.DmgVar = -1;
                du = 0;
            }
            c.DmgUntargeted = du;
            c.Model = card;
            c.ShivKind = CalcShivKind.None;
            c.GenShivs = 0;
            c.IsStormOfSteel = false;
            c.HandConsumed = 1;
            if (card is KnifeTrap)
            {
                c.ShivKind = CalcShivKind.KnifeTrap;
                hasAnyShivCand = true;
            }
            else if (HasShivTag(card))
            {
                c.ShivKind = CalcShivKind.HandShiv;
                hasAnyShivCand = true;
            }
            else if (card is BladeDance)
            {
                int raw = Math.Max(0, card.DynamicVars.Cards.IntValue);
                c.ShivKind = CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
            else if (card is CloakAndDagger)
            {
                int raw = Math.Max(0, card.DynamicVars.Cards.IntValue);
                c.ShivKind = CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
            else if (card is LeadingStrike)
            {
                int raw = Math.Max(0, card.DynamicVars["Shivs"].IntValue);
                c.ShivKind = CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
            else if (card is UpMySleeve)
            {
                int raw = Math.Max(0, card.DynamicVars.Cards.IntValue);
                c.ShivKind = CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
            else if (card is StormOfSteel)
            {
                // Discards all (handCount - 1) remaining hand cards -> creates (handCount - 1) Shivs (upgraded if StormOfSteel+).
                // Replaying discards the Shivs from the first play and replaces them, so count is not multiplied by replayMult.
                int raw = Math.Max(0, handCount - 1);
                c.ShivKind = card.IsUpgraded ? CalcShivKind.GenUpg : CalcShivKind.GenBase;
                c.GenShivs = Math.Min(CardPile.MaxCardsInHand, raw);
                c.IsStormOfSteel = true;
                hasAnyShivCand = true;
            }
            else if (card is HiddenDaggers)
            {
                // Discards up to DynamicVars.Cards (2) cards per play, then adds DynamicVars["Shivs"] (2) Shivs (upgraded if HiddenDaggers+).
                int disc = Math.Min(Math.Max(0, handCount - 1), Math.Max(0, card.DynamicVars.Cards.IntValue) * replayMult);
                int freeAfterDiscard = Math.Max(0, CardPile.MaxCardsInHand - (handCount - 1 - disc));
                int raw = Math.Max(0, card.DynamicVars["Shivs"].IntValue);
                c.ShivKind = card.IsUpgraded ? CalcShivKind.GenUpg : CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeAfterDiscard, raw * replayMult);
                c.HandConsumed = 1 + disc;
                hasAnyShivCand = true;
            }
            else if (card is BladeOfInk)
            {
                int raw = Math.Max(0, card.DynamicVars.Cards.IntValue);
                c.ShivKind = CalcShivKind.GenInky;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
            else if (card is FanOfKnives)
            {
                int raw = Math.Max(0, card.DynamicVars["Shivs"].IntValue);
                c.ShivKind = CalcShivKind.GenBase;
                c.GenShivs = Math.Min(freeSlotsBase, raw * replayMult);
                hasAnyShivCand = true;
            }
        }
        int endBlock = 0;
        if (playerSide)
        {
            endBlock = plating + frostBlock
                + (orichalcum && block == 0 ? _cOrichalcumBlock : 0)
                + (fakeOrichalcum && block == 0 ? _cFakeOrichalcumBlock : 0)
                + (cloakClasp ? hand.Count * _cCloakClaspBlock : 0)
                + (rippleBasin && attacksPlayedTurn == 0 ? _cRippleBasinBlock : 0);
            if (constrict > 0)
            {
                endDmg += constrict;
                AddCalcHit(ref nHits, constrict, poweredAttack: false, unblockable: false);
            }
            endDmg += magicBombTotal;
            endLoss += demiseAmt;
            // InsatiableDominionPower.AfterSideTurnEndLate runs after BeforeSideTurnEnd (endBlock),
            // DoTurnEnd (hand effects), and AfterSideTurnEnd (Constrict/MagicBomb/Demise), and before enemy intents,
            // calling CreatureCmd.Damage(..., DynamicVars.Damage [ValueProp.Unpowered], ...).
            if (insatiableAmt > 0)
            {
                endDmg += insatiableAmt;
                AddCalcHit(ref nHits, intangible ? Math.Min(insatiableAmt, 1) : insatiableAmt, poweredAttack: false, unblockable: false);
            }
        }
        else
        {
            endDmg = 0;
            endLoss = 0;
        }
        CalcCheck(endBlock, 0, "TURN.END_BLOCK");
        CalcCheck(endDmg, 0, "TURN.END_DMG");
        CalcCheck(endLoss, 0, "TURN.END_LOSS");

        // ---- 1.2 incoming (per-hit after player turn-end effects) ----
        Span<int> incomingFrom = stackalloc int[SchemaX1.FoeMaxRows];
        incomingFrom.Clear();
        bool unknownIncoming = false;
        int nIt = _w.Count(T.Intents);
        for (int i = 0; i < nIt; i++)
        {
            int f = _calcFoeOf[_w.Get(T.Intents, i, IntentC.OwnerRow)];
            if (f < 0)
            {
                continue;
            }
            int type = _w.Get(T.Intents, i, IntentC.IntentType);
            if (type == _cHidden || type == _cUnknownIntent)
            {
                unknownIncoming = true;
            }
            int dmg = _w.Get(T.Intents, i, IntentC.DmgSeat0 + s);
            if (dmg >= 0)
            {
                int hits = _w.Get(T.Intents, i, IntentC.Hits);
                incomingFrom[f] += dmg * hits;
                for (int h = 0; h < hits; h++)
                {
                    AddCalcHit(ref nHits, dmg, poweredAttack: true, unblockable: false);
                }
            }
        }
        int incoming = 0;
        for (int f = 0; f < nFoe; f++)
        {
            incoming += incomingFrom[f];
        }

        // ---- BLOCK_REACHABLE ----
        _paying.Clear();
        _payKeys.Clear();
        int freeSum = 0, freeCount = 0;
        bool freeUsedAttack = false;
        if (limits.MaxCards > 0)
        {
            for (int i = 0; i < nCand; i++)
            {
                ref CalcCard c = ref _calcCards[i];
                if (c.Block <= 0)
                {
                    continue; // X / StarX cards have block 0
                }
                if (c.IsSkill && limits.MaxSkills <= 0)
                {
                    continue;
                }
                bool mustOptimize = c.FreeMask != 0 || limits.MaxCards < int.MaxValue || (c.IsSkill && limits.MaxSkills < int.MaxValue);
                if (!mustOptimize && c.Cost == 0 && c.Star == 0 && !c.UsesArrow)
                {
                    freeSum += c.Block;
                    freeCount++;
                    if (c.IsAttack)
                    {
                        freeUsedAttack = true;
                    }
                }
                else
                {
                    _paying.Add(i);
                    _payKeys.Add(CalcKey(c.Block, c.Pos));
                }
            }
        }
        bool blockCapped = CalcCap();
        int nk = _paying.Count;
        for (int k = 0; k < nk; k++)
        {
            ref CalcCard c = ref _calcCards[_paying[k]];
            _kCost[k] = c.Cost;
            _kStar[k] = c.Star;
            _kArrow[k] = c.UsesArrow ? 1 : 0;
            _kFreeMask[k] = c.FreeMask;
            _kVal[k] = c.Block;
            _kX[k] = false;
            _kStarX[k] = false;
            _kSkill[k] = c.IsSkill;
            _kAttack[k] = c.IsAttack;
        }
        int bestBlock = CalcBest(nk, energy, stars, arrows, limits, null, 0, freePbBonus: 0, shivMode: false, out int bestBlockCards, out bool bestBlockUsedAttack);
        int blockReachable = CalcCheck(freeSum + bestBlock, 0, "TURN.BLOCK_REACHABLE");

        // ---- 1.5 TURN row ----
        int aNow = block + endBlock;
        int blockCardsUsed = freeCount + bestBlockCards;
        bool blockUsedAttack = freeUsedAttack || bestBlockUsedAttack;
        int bestAlwaysEndBlock = playerSide
            ? plating + frostBlock
              + (cloakClasp ? Math.Max(0, hand.Count - blockCardsUsed) * _cCloakClaspBlock : 0)
              + (rippleBasin && attacksPlayedTurn == 0 && !blockUsedAttack ? _cRippleBasinBlock : 0)
            : 0;
        int aBest = Math.Max(aNow, block + bestAlwaysEndBlock + blockReachable);
        int lossNow = CalcSimLoss(nHits, aNow, ostyHp, intangible, tungstenRod, beatingRemCap, buffers);
        int lossMin = Math.Min(lossNow, CalcSimLoss(nHits, aBest, ostyHp, intangible, tungstenRod, beatingRemCap, buffers));
        Span<int> tr = _w.AddCalcRow(FrameWriter.CalcTurn);
        tr[TurnC.OwnerRow] = p;
        tr[TurnC.Hp] = hp;
        tr[TurnC.Block] = block;
        tr[TurnC.Incoming] = CalcCheck(incoming, 0, "TURN.INCOMING");
        tr[TurnC.EndBlock] = endBlock;
        tr[TurnC.EndDmg] = endDmg;
        tr[TurnC.EndLoss] = endLoss;
        tr[TurnC.HpLossNow] = lossNow;
        tr[TurnC.BlockReachable] = blockReachable;
        tr[TurnC.HpLossMin] = lossMin;
        tr[TurnC.Flags] = (lossNow >= hp ? TurnFlag.LethalNow : 0) | (lossMin >= hp ? TurnFlag.LethalUnavoidable : 0)
            | (unknownIncoming ? TurnFlag.UnknownIncoming : 0) | (reduced ? TurnFlag.Reduced : 0) | (blockCapped ? TurnFlag.Capped : 0);
        Stats.CalcTurnRows++;
        Stats.CalcMaxima++;
        if (blockCapped)
        {
            Stats.CalcCapped++;
        }

        if (!emitFoe)
        {
            return;
        }

        // ---- 1.6 FOE rows ----
        int allyCount = _cs!._allies.Count;
        bool bindCalcShivs = hasAnyShivCand && nFoe > 0;
        if (bindCalcShivs)
        {
            EnsureCalcShivs();
            _calcShivBase!._owner = player;
            _calcShivUpg!._owner = player;
            _calcShivInky!._owner = player;
            _calcShivUpgInky!._owner = player;
        }
        try
        {
            for (int f = 0; f < nFoe; f++)
            {
                int e = _calcFoes[f];
                bool hittable = _w.Get(T.Creatures, e, CreatureC.Hittable) == 1;
                int ehp = _w.Get(T.Creatures, e, CreatureC.Hp);
                int eBlock = _w.Get(T.Creatures, e, CreatureC.Block);
                int toKill = ehp >= 0 ? ehp + eBlock : -1;
                if (toKill != -1)
                {
                    CalcCheck(toKill, 1, "FOE.TO_KILL");
                }
                int dmg = 0;
                bool capped = false;
                if (hittable)
                {
                    Stats.CalcMaxima++;
                    int ei = e - allyCount;
                    Creature enemy = _cs._enemies[ei];
                    dmg = CalcDamage(player, pcs, e, enemy, nCand, nHittable, energy, stars, arrows, limits, pbLiveAmt, hasAnyShivCand, out capped);
                    if (playerSide)
                    {
                        if (aoePassive > 0)
                        {
                            dmg += aoePassive;
                        }
                        if (nHittable == 1 && lightningPassive > 0)
                        {
                            dmg += lightningPassive;
                        }
                    }
                    if (hardenedShellRem[f] != int.MaxValue)
                    {
                        dmg = Math.Min(dmg, eBlock + hardenedShellRem[f]);
                    }
                    if (capped)
                    {
                        Stats.CalcCapped++;
                    }
                }
                bool kill = false;
                if (ehp >= 0 && !guarded[f])
                {
                    int hpAfterDmg = ehp - Math.Max(0, dmg - eBlock);
                    int poison = Math.Max(0, _w.Get(T.Creatures, e, CreatureC.PoisonNextTurn));
                    int doom = doomAmt[f];
                    kill = hpAfterDmg <= 0
                        || (playerSide && (hpAfterDmg <= poison || (doom > 0 && !foeHeals[f] && hpAfterDmg - poison <= doom)));
                }
                Span<int> fr = _w.AddCalcRow(FrameWriter.CalcFoe);
                fr[FoeC.OwnerRow] = e;
                fr[FoeC.ToKill] = toKill;
                fr[FoeC.DmgReachable] = CalcCheck(dmg, 0, "FOE.DMG_REACHABLE");
                fr[FoeC.IncomingFrom] = CalcCheck(incomingFrom[f], 0, "FOE.INCOMING_FROM");
                fr[FoeC.Flags] = (kill ? FoeFlag.Kill : 0) | (guarded[f] ? FoeFlag.Guarded : 0)
                    | (ehp < 0 ? FoeFlag.HpHidden : 0) | (capped ? FoeFlag.Capped : 0) | (hittable ? 0 : FoeFlag.Unhittable);
                Stats.CalcFoeRows++;
            }
        }
        finally
        {
            if (bindCalcShivs)
            {
                _calcShivBase!._owner = null;
                _calcShivUpg!._owner = null;
                _calcShivInky!._owner = null;
                _calcShivUpgInky!._owner = null;
            }
            for (int i = 0; i < nCand; i++)
            {
                _calcCards[i].Model = null;
            }
        }
    }

    /// <summary>SHOWN of the card's staged VARS row (var id, target row); negative values clamp to 0.</summary>
    private bool CalcVar(int nv, int varId, int targetRow, out int shown, bool allowEnchant = false)
    {
        for (int k = 0; k < nv; k++)
        {
            ReadOnlySpan<int> v = _w.StagedVar(_calcVarIdx[k]);
            if (v[VarC.VarId] == varId && v[VarC.TargetRow] == targetRow
                && (allowEnchant || (v[VarC.Flags] & VarFlag.Enchantment) == 0))
            {
                shown = Math.Max(v[VarC.Shown], 0);
                return true;
            }
        }
        shown = 0;
        return false;
    }

    /// <summary>
    /// Reads an unprinted CalculatedHits / HitCount dynamic var directly from a live hand CardModel (e.g. TWIN_SHOT,
    /// whose HitCountVar(2) has printed=false and is omitted from wire VARS). Pure read: never mutates PreviewValue.
    /// </summary>
    private static bool TryReadUnprintedHits(CardModel card, out int hits)
    {
        DynamicVarSet vars = card.DynamicVars;
        if (vars.Count == 0)
        {
            hits = 0;
            return false;
        }
        DynamicVar? dv = null;
        if (vars.TryGetValue("CalculatedHits", out DynamicVar? calcDv) && IsNumeric(calcDv))
        {
            dv = calcDv;
        }
        else if (vars.TryGetValue("HitCount", out DynamicVar? hitDv) && IsNumeric(hitDv))
        {
            dv = hitDv;
        }
        if (dv == null)
        {
            hits = 0;
            return false;
        }
        int raw = dv is CalculatedVar cv ? (int)cv.Calculate(null) : dv.IntValue;
        if ((dv is HitCountVar || dv is CalculatedHitCountVar) && card.CombatState != null && card.Owner != null)
        {
            raw = (int)Hook.ModifyAttackHitCount(card.CombatState, DamageCmd.Attack(0m).FromCard(card, null), raw);
        }
        hits = Math.Max(raw, 0);
        return true;
    }

    /// <summary>Cap key: larger value first, then lower POS (sorted descending).</summary>
    private static long CalcKey(long value, int pos) => (value << 20) | (uint)(0xFFFFF - pos);

    /// <summary>Keeps the CalcMaxItems paying items with the largest key (contract 1.4); true = CAPPED.</summary>
    private bool CalcCap()
    {
        int n = _paying.Count;
        if (n <= SchemaX1.CalcMaxItems)
        {
            return false;
        }
        // selection by key, descending; keys are unique (POS is unique in a hand)
        for (int i = 0; i < SchemaX1.CalcMaxItems; i++)
        {
            int best = i;
            for (int j = i + 1; j < n; j++)
            {
                if (_payKeys[j] > _payKeys[best])
                {
                    best = j;
                }
            }
            (_payKeys[i], _payKeys[best]) = (_payKeys[best], _payKeys[i]);
            (_paying[i], _paying[best]) = (_paying[best], _paying[i]);
        }
        _paying.RemoveRange(SchemaX1.CalcMaxItems, n - SchemaX1.CalcMaxItems);
        _payKeys.RemoveRange(SchemaX1.CalcMaxItems, n - SchemaX1.CalcMaxItems);
        return true;
    }

    private static bool HasShivTag(CardModel card)
    {
        foreach (CardTag tag in card.Tags)
        {
            if (tag == CardTag.Shiv)
            {
                return true;
            }
        }
        return false;
    }

    private void EnsureCalcShivs()
    {
        if (_calcShivBase != null)
        {
            return;
        }
        _calcShivBase = (Shiv)ModelDb.Card<Shiv>().ToMutable();
        _calcShivBase.UpgradePreviewType = CardUpgradePreviewType.Combat;

        _calcShivUpg = (Shiv)ModelDb.Card<Shiv>().ToMutable();
        _calcShivUpg.UpgradeInternal();
        _calcShivUpg.FinalizeUpgradeInternal();
        _calcShivUpg.UpgradePreviewType = CardUpgradePreviewType.Combat;

        _calcShivInky = (Shiv)ModelDb.Card<Shiv>().ToMutable();
        _calcShivInky.EnchantInternal(ModelDb.Enchantment<Inky>().ToMutable(), 1m);
        _calcShivInky.UpgradePreviewType = CardUpgradePreviewType.Combat;

        _calcShivUpgInky = (Shiv)ModelDb.Card<Shiv>().ToMutable();
        _calcShivUpgInky.UpgradeInternal();
        _calcShivUpgInky.FinalizeUpgradeInternal();
        _calcShivUpgInky.EnchantInternal(ModelDb.Enchantment<Inky>().ToMutable(), 1m);
        _calcShivUpgInky.UpgradePreviewType = CardUpgradePreviewType.Combat;
    }

    /// <summary>
    /// Exact single-Shiv preview damage against <paramref name="target"/> using the game pipeline
    /// (HookCache.ModifyDamage + CreatureCmd.GetDamageResultsPreview). When <paramref name="subtractPb"/> &gt; 0,
    /// cancels the live PhantomBladesPower additive bonus before Multiplicative/Cap/DamageResultsPreview hooks run.
    /// Pure read: mutates no game state.
    /// </summary>
    private int CalcShivDamageRaw(Player player, Creature target, CardModel shivCard, decimal baseDmg, int subtractPb)
    {
        decimal num;
        if (subtractPb > 0)
        {
            EnchantmentModel? ench = shivCard.Enchantment;
            decimal emul = ench != null ? ench.EnchantDamageMultiplicative(baseDmg, ValueProp.Move) : 1m;
            if (emul == 1m)
            {
                num = _hooks.ModifyDamage(_run, _cs, target, player.Creature, baseDmg - subtractPb, ValueProp.Move, shivCard, null, ModifyDamageHookType.All, CardPreviewMode.Normal);
            }
            else
            {
                decimal postEnch = baseDmg;
                postEnch += ench!.EnchantDamageAdditive(postEnch, ValueProp.Move);
                postEnch *= emul;
                num = Math.Max(0m, Hook.ModifyDamageInternal(_run, _cs, target, player.Creature, postEnch - subtractPb, ValueProp.Move, shivCard, null, ModifyDamageHookType.All, out _));
            }
        }
        else
        {
            num = _hooks.ModifyDamage(_run, _cs, target, player.Creature, baseDmg, ValueProp.Move, shivCard, null, ModifyDamageHookType.All, CardPreviewMode.Normal);
        }
        List<DamageResult> results = CreatureCmd.GetDamageResultsPreview(_run, _cs, target, num, ValueProp.Move, player.Creature, shivCard);
        int sum = 0;
        for (int i = 0; i < results.Count; i++)
        {
            sum += results[i].TotalDamage + results[i].OverkillDamage;
        }
        return Math.Max(0, sum);
    }

    private void CalcShivDamagePair(Player player, Creature target, CardModel shivCard, decimal baseDmg, int pbLiveAmt, out int withPb, out int noPb)
    {
        withPb = CalcShivDamageRaw(player, target, shivCard, baseDmg, subtractPb: 0);
        noPb = pbLiveAmt > 0 ? Math.Min(withPb, CalcShivDamageRaw(player, target, shivCard, baseDmg, subtractPb: pbLiveAmt)) : withPb;
    }

    private void GetProtoShivDamage(ref CalcShivProtoCache cache, Player player, Creature enemy, CalcShivKind kind, int pbLiveAmt, out int withPb, out int noPb)
    {
        switch (kind)
        {
            case CalcShivKind.GenBase:
                if (!cache.HasBase)
                {
                    CalcShivDamagePair(player, enemy, _calcShivBase!, _calcShivBase!.DynamicVars.Damage.BaseValue, pbLiveAmt, out cache.BaseWithPb, out cache.BaseNoPb);
                    cache.HasBase = true;
                }
                withPb = cache.BaseWithPb;
                noPb = cache.BaseNoPb;
                return;
            case CalcShivKind.GenUpg:
                if (!cache.HasUpg)
                {
                    CalcShivDamagePair(player, enemy, _calcShivUpg!, _calcShivUpg!.DynamicVars.Damage.BaseValue, pbLiveAmt, out cache.UpgWithPb, out cache.UpgNoPb);
                    cache.HasUpg = true;
                }
                withPb = cache.UpgWithPb;
                noPb = cache.UpgNoPb;
                return;
            case CalcShivKind.GenInky:
                if (!cache.HasInky)
                {
                    CalcShivDamagePair(player, enemy, _calcShivInky!, _calcShivInky!.DynamicVars.Damage.BaseValue, pbLiveAmt, out cache.InkyWithPb, out cache.InkyNoPb);
                    cache.HasInky = true;
                }
                withPb = cache.InkyWithPb;
                noPb = cache.InkyNoPb;
                return;
            default:
                if (!cache.HasUpgInky)
                {
                    CalcShivDamagePair(player, enemy, _calcShivUpgInky!, _calcShivUpgInky!.DynamicVars.Damage.BaseValue, pbLiveAmt, out cache.UpgInkyWithPb, out cache.UpgInkyNoPb);
                    cache.HasUpgInky = true;
                }
                withPb = cache.UpgInkyWithPb;
                noPb = cache.UpgInkyNoPb;
                return;
        }
    }

    /// <summary>DMG_REACHABLE(e) (contract 1.4) for a hittable enemy row <paramref name="e"/>.</summary>
    private int CalcDamage(Player player, PlayerCombatState pcs, int e, Creature enemy, int nCand, int nHittable, int energy, int stars, int arrows, in CalcLimits limits, int pbLiveAmt, bool hasAnyShivCand, out bool capped)
    {
        if (limits.MaxCards <= 0)
        {
            capped = false;
            return 0;
        }
        _paying.Clear();
        _payKeys.Clear();
        int freeSum = 0;
        int freePbBonus = 0;
        Span<int> per = stackalloc int[nCand];
        Span<int> val = stackalloc int[nCand];
        Span<int> pbBonusArr = stackalloc int[nCand];
        Span<int> genShivsArr = stackalloc int[nCand];
        Span<int> genShivDmgArr = stackalloc int[nCand];
        Span<bool> aimsAt = stackalloc bool[nCand];
        CalcShivProtoCache shivCache = default;
        bool hasStormOfSteel = false;
        if (hasAnyShivCand)
        {
            for (int i = 0; i < nCand; i++)
            {
                ref CalcCard c = ref _calcCards[i];
                if (c.IsStormOfSteel && c.GenShivs > 0 && !(c.IsSkill && limits.MaxSkills <= 0))
                {
                    hasStormOfSteel = true;
                    break;
                }
            }
        }
        for (int i = 0; i < nCand; i++)
        {
            ref CalcCard c = ref _calcCards[i];
            if (c.IsSkill && limits.MaxSkills <= 0)
            {
                continue;
            }
            int pe = c.DmgUntargeted;
            if (c.DmgVar >= 0)
            {
                int nv = _w.CollectVarsOf(T.Cards, c.Row, _calcVarIdx);
                pe = CalcVar(nv, c.DmgVar, e, out int targeted, c.DmgAllowEnchant) ? targeted : c.DmgUntargeted;
            }
            // e is hittable here (the caller skips the rest)
            bool aims = c.Tt is TargetType.AnyEnemy or TargetType.AllEnemies || (c.Tt == TargetType.RandomEnemy && nHittable == 1);
            per[i] = pe;
            aimsAt[i] = aims;
            int v = aims ? pe * c.Hits * c.ReplayMult : 0;
            int pbB = 0;
            int gShivs = 0;
            int gShivDmg = 0;
            if (c.ShivKind == CalcShivKind.HandShiv)
            {
                if (aims && pbLiveAmt > 0 && c.Hits > 0 && c.ReplayMult > 0)
                {
                    CardModel shivCard = c.Model!;
                    int peNoPb = Math.Min(pe, CalcShivDamageRaw(player, enemy, shivCard, shivCard.DynamicVars.Damage.BaseValue, subtractPb: pbLiveAmt));
                    v = peNoPb * c.Hits * c.ReplayMult;
                    pbB = Math.Max(0, pe - peNoPb);
                }
            }
            else if (c.ShivKind is CalcShivKind.GenBase or CalcShivKind.GenUpg or CalcShivKind.GenInky)
            {
                if (c.GenShivs > 0 && limits.MaxCards > 1)
                {
                    GetProtoShivDamage(ref shivCache, player, enemy, c.ShivKind, pbLiveAmt, out int sWithPb, out int sNoPb);
                    gShivs = c.GenShivs;
                    gShivDmg = sNoPb;
                    v += gShivs * sNoPb;
                    pbB = Math.Max(0, sWithPb - sNoPb);
                }
            }
            else if (c.ShivKind == CalcShivKind.KnifeTrap && aims)
            {
                bool ktUpg = c.Model!.IsUpgraded;
                IReadOnlyList<CardModel> exhaust = pcs.ExhaustPile.Cards;
                int ktNoPbSum = 0;
                int ktPbMax = 0;
                for (int ei = 0; ei < exhaust.Count; ei++)
                {
                    CardModel ex = exhaust[ei];
                    if (!HasShivTag(ex))
                    {
                        continue;
                    }
                    int exWithPb, exNoPb;
                    if (ex.Enchantment == null)
                    {
                        CalcShivKind k = (ktUpg || ex.IsUpgraded) ? CalcShivKind.GenUpg : CalcShivKind.GenBase;
                        GetProtoShivDamage(ref shivCache, player, enemy, k, pbLiveAmt, out exWithPb, out exNoPb);
                    }
                    else if (ktUpg && !ex.IsUpgraded && ex.Enchantment is Inky)
                    {
                        GetProtoShivDamage(ref shivCache, player, enemy, CalcShivKind.GenUpgInky, pbLiveAmt, out exWithPb, out exNoPb);
                    }
                    else
                    {
                        decimal bd = ex.DynamicVars.Damage.BaseValue + (ktUpg && !ex.IsUpgraded ? 2m : 0m);
                        CalcShivDamagePair(player, enemy, ex, bd, pbLiveAmt, out exWithPb, out exNoPb);
                    }
                    ktNoPbSum += exNoPb;
                    int exPb = Math.Max(0, exWithPb - exNoPb);
                    if (exPb > ktPbMax)
                    {
                        ktPbMax = exPb;
                    }
                }
                v = ktNoPbSum * c.ReplayMult;
                pbB = ktPbMax;
            }
            val[i] = v;
            pbBonusArr[i] = pbB;
            genShivsArr[i] = gShivs;
            genShivDmgArr[i] = gShivDmg;
            if (!(v > 0 || pbB > 0 || ((c.IsX || c.IsStarX) && aims && pe > 0)))
            {
                continue;
            }
            bool mustOptimize = c.FreeMask != 0 || limits.MaxCards < int.MaxValue || (c.IsSkill && limits.MaxSkills < int.MaxValue) || hasStormOfSteel;
            if (!mustOptimize && !c.IsX && !c.IsStarX && !c.UsesArrow && c.Cost == 0 && c.Star == 0)
            {
                freeSum += v;
                if (pbB > freePbBonus)
                {
                    freePbBonus = pbB;
                }
                continue;
            }
            _paying.Add(i);
            long capEst = c.IsX ? (long)pe * c.ReplayMult * energy : (c.IsStarX ? (long)pe * c.ReplayMult * stars : (long)v + pbB);
            _payKeys.Add(CalcKey(capEst, c.Pos));
        }
        capped = CalcCap();
        int nk = _paying.Count;
        Span<int> xPer = stackalloc int[nk];
        bool shivMode = hasAnyShivCand;
        for (int k = 0; k < nk; k++)
        {
            int i = _paying[k];
            ref CalcCard c = ref _calcCards[i];
            _kCost[k] = c.Cost;
            _kStar[k] = c.Star;
            _kArrow[k] = c.UsesArrow ? 1 : 0;
            _kFreeMask[k] = c.FreeMask;
            _kX[k] = c.IsX;
            _kStarX[k] = c.IsStarX;
            _kSkill[k] = c.IsSkill;
            _kAttack[k] = c.IsAttack;
            _kPbBonus[k] = pbBonusArr[i];
            _kStorm[k] = c.IsStormOfSteel;
            _kHandConsumed[k] = c.HandConsumed;
            _kGenShivs[k] = genShivsArr[i];
            _kGenShivDmg[k] = genShivDmgArr[i];
            // X / StarX card: with a printed hit count its value is per * hits * replay; without one, per * replay * (resource left)
            bool varHits = (c.IsX || c.IsStarX) && !c.HasHits;
            _kVal[k] = varHits ? 0 : val[i];
            xPer[k] = varHits && aimsAt[i] ? per[i] * c.ReplayMult : 0;
        }
        return freeSum + CalcBest(nk, energy, stars, arrows, limits, xPer, nk, freePbBonus, shivMode, out _, out _);
    }

    private void CalcApplyEnergyWaiver(int m, int nk, int bit, int count, Span<bool> engWaived, ref int effCost)
    {
        for (int c = 0; c < count; c++)
        {
            int bestK = -1, bestCost = 0;
            for (int k = 0; k < nk; k++)
            {
                if ((m & (1 << k)) != 0 && !engWaived[k] && (_kFreeMask[k] & bit) != 0 && _kCost[k] > bestCost)
                {
                    bestCost = _kCost[k];
                    bestK = k;
                }
            }
            if (bestK < 0)
            {
                break;
            }
            engWaived[bestK] = true;
            effCost -= bestCost;
        }
    }

    private void CalcApplyWaivers(int m, int nk, int stars, in CalcLimits lim, int rawCost, int rawStar, out int effCost, out int effStar)
    {
        effCost = rawCost;
        effStar = rawStar;
        if (rawCost == 0 && rawStar == 0)
        {
            return;
        }
        Span<bool> engWaived = stackalloc bool[SchemaX1.CalcMaxItems];
        Span<bool> starWaived = stackalloc bool[SchemaX1.CalcMaxItems];
        engWaived.Clear();
        starWaived.Clear();
        if (lim.FreeAtk > 0)
        {
            CalcApplyEnergyWaiver(m, nk, FreeBitAttack, lim.FreeAtk, engWaived, ref effCost);
        }
        if (lim.FreeSkl > 0)
        {
            CalcApplyEnergyWaiver(m, nk, FreeBitSkill, lim.FreeSkl, engWaived, ref effCost);
        }
        if (lim.FreePwr > 0)
        {
            CalcApplyEnergyWaiver(m, nk, FreeBitPower, lim.FreePwr, engWaived, ref effCost);
        }
        if (lim.FreeEth > 0)
        {
            CalcApplyEnergyWaiver(m, nk, FreeBitEthereal, lim.FreeEth, engWaived, ref effCost);
        }
        if (lim.FreeAnyEng > 0)
        {
            CalcApplyEnergyWaiver(m, nk, FreeBitAnyEng, lim.FreeAnyEng, engWaived, ref effCost);
        }
        if (lim.FreeAnyBoth > 0)
        {
            for (int c = 0; c < lim.FreeAnyBoth; c++)
            {
                bool needStar = effStar > stars;
                int bestK = -1, bestScore = 0;
                for (int k = 0; k < nk; k++)
                {
                    if ((m & (1 << k)) == 0 || (_kFreeMask[k] & FreeBitAnyBoth) == 0)
                    {
                        continue;
                    }
                    int eSave = engWaived[k] ? 0 : _kCost[k];
                    int sSave = starWaived[k] ? 0 : _kStar[k];
                    int score = needStar ? (sSave * 100 + eSave) : (eSave * 100 + sSave);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestK = k;
                    }
                }
                if (bestK < 0)
                {
                    break;
                }
                if (!engWaived[bestK])
                {
                    engWaived[bestK] = true;
                    effCost -= _kCost[bestK];
                }
                if (!starWaived[bestK])
                {
                    starWaived[bestK] = true;
                    effStar -= _kStar[bestK];
                }
            }
        }
    }

    /// <summary>
    /// Exact 0/1 maximum over subsets of the nk paying items (_kCost/_kStar/_kArrow/_kVal/_kX/_kStarX/_kFreeMask) within
    /// energy, stars, available arrows, card/skill play caps, and limited free-cost waivers; at most one X, one StarX,
    /// and (when shivMode) one StormOfSteel item, plus at most one Phantom Blades first-Shiv bonus across the subset.
    /// </summary>
    private int CalcBest(int nk, int energy, int stars, int arrows, in CalcLimits lim, Span<int> xPer, int nx, int freePbBonus, bool shivMode, out int bestCards, out bool bestUsedAttack)
    {
        int best = shivMode ? freePbBonus : 0;
        int bestMask = 0;
        int full = 1 << nk;
        bool hasWaivers = lim.HasFreeWaivers;
        _mCost[0] = 0;
        _mStar[0] = 0;
        _mArrow[0] = 0;
        _mVal[0] = 0;
        _mX[0] = 0;
        _mStarX[0] = 0;
        _mCards[0] = 0;
        _mSkills[0] = 0;
        if (shivMode)
        {
            _mPbBonus[0] = 0;
            _mHandConsumed[0] = 0;
            _mGenShivs[0] = 0;
            _mStorm[0] = 0;
        }
        for (int m = 1; m < full; m++)
        {
            int low = BitOperations.TrailingZeroCount(m);
            int prev = m & (m - 1);
            _mCost[m] = _mCost[prev] + _kCost[low];
            _mStar[m] = _mStar[prev] + _kStar[low];
            _mArrow[m] = _mArrow[prev] + _kArrow[low];
            _mVal[m] = _mVal[prev] + _kVal[low];
            _mX[m] = _mX[prev] + (_kX[low] ? 1 : 0);
            _mStarX[m] = _mStarX[prev] + (_kStarX[low] ? 1 : 0);
            _mCards[m] = _mCards[prev] + 1;
            _mSkills[m] = _mSkills[prev] + (_kSkill[low] ? 1 : 0);
            if (shivMode)
            {
                _mPbBonus[m] = Math.Max(_mPbBonus[prev], _kPbBonus[low]);
                _mHandConsumed[m] = _mHandConsumed[prev] + _kHandConsumed[low];
                _mGenShivs[m] = _mGenShivs[prev] + _kGenShivs[low];
                _mStorm[m] = _mStorm[prev] + (_kStorm[low] ? 1 : 0);
                if (_mStorm[m] > 1)
                {
                    continue;
                }
            }
            if (_mArrow[m] > arrows || _mX[m] > 1 || _mStarX[m] > 1 || _mCards[m] > lim.MaxCards || _mSkills[m] > lim.MaxSkills)
            {
                continue;
            }
            int effCost = _mCost[m];
            int effStar = _mStar[m];
            if (hasWaivers)
            {
                CalcApplyWaivers(m, nk, stars, lim, effCost, effStar, out effCost, out effStar);
            }
            if (effCost > energy || effStar > stars)
            {
                continue;
            }
            int v = _mVal[m];
            if (_mX[m] == 1 && nx > 0)
            {
                for (int k = 0; k < nk; k++)
                {
                    if (_kX[k] && (m & (1 << k)) != 0)
                    {
                        v += xPer[k] * (energy - effCost);
                        break;
                    }
                }
            }
            if (_mStarX[m] == 1 && nx > 0)
            {
                for (int k = 0; k < nk; k++)
                {
                    if (_kStarX[k] && (m & (1 << k)) != 0)
                    {
                        v += xPer[k] * (stars - effStar);
                        break;
                    }
                }
            }
            if (shivMode)
            {
                int pb = Math.Max(freePbBonus, _mPbBonus[m]);
                int totalGenShivs = _mGenShivs[m];
                int stormRem = 0;
                if (_mStorm[m] == 1)
                {
                    int stormK = 0;
                    for (int k = 0; k < nk; k++)
                    {
                        if (_kStorm[k] && (m & (1 << k)) != 0)
                        {
                            stormK = k;
                            break;
                        }
                    }
                    int mNoStorm = m ^ (1 << stormK);
                    int otherConsumed = _mHandConsumed[mNoStorm];
                    int baseStormShivs = _kGenShivs[stormK];
                    stormRem = Math.Max(0, baseStormShivs - otherConsumed);
                    int stormDrop = baseStormShivs - stormRem;
                    v -= stormDrop * _kGenShivDmg[stormK];
                    totalGenShivs -= stormDrop;
                    if (stormRem == 0)
                    {
                        pb = Math.Max(freePbBonus, _mPbBonus[mNoStorm]);
                    }
                }
                if (lim.MaxCards < int.MaxValue && totalGenShivs > lim.MaxCards - _mCards[m])
                {
                    int remPlays = lim.MaxCards - _mCards[m];
                    int allGenDmg = 0;
                    int nonGenPb = freePbBonus;
                    for (int k = 0; k < nk; k++)
                    {
                        if ((m & (1 << k)) == 0)
                        {
                            continue;
                        }
                        if (_kGenShivs[k] > 0)
                        {
                            int cnt = _kStorm[k] ? stormRem : _kGenShivs[k];
                            allGenDmg += cnt * _kGenShivDmg[k];
                        }
                        else if (_kPbBonus[k] > nonGenPb)
                        {
                            nonGenPb = _kPbBonus[k];
                        }
                    }
                    v -= allGenDmg;
                    int left = remPlays;
                    int bestGenPb = 0;
                    int usedMask = 0;
                    while (left > 0)
                    {
                        int bestK = -1, bestDmg = -1, bestCnt = 0;
                        for (int k = 0; k < nk; k++)
                        {
                            if ((m & (1 << k)) == 0 || (usedMask & (1 << k)) != 0 || _kGenShivs[k] <= 0)
                            {
                                continue;
                            }
                            int cnt = _kStorm[k] ? stormRem : _kGenShivs[k];
                            if (cnt <= 0)
                            {
                                continue;
                            }
                            int dmg = _kGenShivDmg[k];
                            if (bestK < 0 || dmg > bestDmg || (dmg == bestDmg && _kPbBonus[k] > _kPbBonus[bestK]))
                            {
                                bestK = k;
                                bestDmg = dmg;
                                bestCnt = cnt;
                            }
                        }
                        if (bestK < 0)
                        {
                            break;
                        }
                        usedMask |= 1 << bestK;
                        int take = Math.Min(left, bestCnt);
                        v += take * bestDmg;
                        left -= take;
                        if (_kPbBonus[bestK] > bestGenPb)
                        {
                            bestGenPb = _kPbBonus[bestK];
                        }
                    }
                    pb = Math.Max(nonGenPb, bestGenPb);
                }
                v += pb;
            }
            if (v > best)
            {
                best = v;
                bestMask = m;
            }
        }
        bestCards = _mCards[bestMask];
        bestUsedAttack = false;
        if (bestMask != 0)
        {
            for (int k = 0; k < nk; k++)
            {
                if (_kAttack[k] && (bestMask & (1 << k)) != 0)
                {
                    bestUsedAttack = true;
                    break;
                }
            }
        }
        return best;
    }

    // =====================================================================================================
    //  ROUTE (contract 1.7)
    // =====================================================================================================

    private const int RouteInf = int.MaxValue / 4;
    private readonly int[] _rType = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rChildStart = new int[SchemaX1.RouteMaxRows + 1];
    private readonly int[] _rChild = new int[512];
    private readonly int[] _rOutDeg = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rColor = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rOrder = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rStack = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rIter = new int[SchemaX1.RouteMaxRows];
    private readonly int[] _rBoss = new int[SchemaX1.RouteMaxRows], _rRest = new int[SchemaX1.RouteMaxRows], _rShop = new int[SchemaX1.RouteMaxRows],
        _rERest = new int[SchemaX1.RouteMaxRows], _rFRest = new int[SchemaX1.RouteMaxRows], _rEBoss = new int[SchemaX1.RouteMaxRows],
        _rFBoss = new int[SchemaX1.RouteMaxRows];
    private readonly ulong[] _rReachLo = new ulong[SchemaX1.RouteMaxRows], _rReachHi = new ulong[SchemaX1.RouteMaxRows];

    private void CalcRoute()
    {
        int n = _w.Count(T.MapNodes);
        if (n > SchemaX1.RouteMaxRows)
        {
            throw new InvalidOperationException($"calc: {n} MAP_NODES rows > {SchemaX1.RouteMaxRows}");
        }
        int boss = -1, second = -1;
        for (int i = 0; i < n; i++)
        {
            int fl = _w.Get(T.MapNodes, i, MapNodeC.Flags);
            if ((fl & MapNodeFlag.Boss) != 0)
            {
                if (boss >= 0)
                {
                    throw new InvalidOperationException("calc: two BOSS map nodes");
                }
                boss = i;
            }
            if ((fl & MapNodeFlag.SecondBoss) != 0)
            {
                if (second >= 0)
                {
                    throw new InvalidOperationException("calc: two SECOND_BOSS map nodes");
                }
                second = i;
            }
            _rType[i] = _w.Get(T.MapNodes, i, MapNodeC.PointType);
            _rOutDeg[i] = 0;
        }
        if (boss < 0)
        {
            throw new InvalidOperationException("calc: no BOSS map node");
        }
        // ---- adjacency (CSR): MAP_EDGES + (m -> BOSS) for sinks + (BOSS -> SECOND_BOSS) ----
        int ne = _w.Count(T.MapEdges);
        for (int k = 0; k < ne; k++)
        {
            int from = _w.Get(T.MapEdges, k, MapEdgeC.From), to = _w.Get(T.MapEdges, k, MapEdgeC.To);
            if ((uint)from >= (uint)n || (uint)to >= (uint)n)
            {
                throw new InvalidOperationException($"calc: MAP_EDGES row {k} ({from} -> {to}) outside {n} nodes");
            }
            _rOutDeg[from]++;
        }
        bool bossToSecond = false;
        if (second >= 0)
        {
            for (int k = 0; k < ne; k++)
            {
                if (_w.Get(T.MapEdges, k, MapEdgeC.From) == boss && _w.Get(T.MapEdges, k, MapEdgeC.To) == second)
                {
                    bossToSecond = true;
                }
            }
        }
        int total = 0;
        for (int i = 0; i < n; i++)
        {
            _rChildStart[i] = total;
            int deg = _rOutDeg[i];
            if (deg == 0 && i != boss && i != second)
            {
                deg = 1; // the added edge to the boss
            }
            if (i == boss && second >= 0 && !bossToSecond)
            {
                deg++;
            }
            total += deg;
        }
        _rChildStart[n] = total;
        if (total > _rChild.Length)
        {
            throw new InvalidOperationException($"calc: {total} map edges");
        }
        Span<int> fill = stackalloc int[n];
        for (int i = 0; i < n; i++)
        {
            fill[i] = _rChildStart[i];
        }
        for (int k = 0; k < ne; k++)
        {
            int from = _w.Get(T.MapEdges, k, MapEdgeC.From);
            _rChild[fill[from]++] = _w.Get(T.MapEdges, k, MapEdgeC.To);
        }
        for (int i = 0; i < n; i++)
        {
            if (_rOutDeg[i] == 0 && i != boss && i != second)
            {
                _rChild[fill[i]++] = boss;
            }
            if (i == boss && second >= 0 && !bossToSecond)
            {
                _rChild[fill[i]++] = second;
            }
        }

        // ---- post-order DFS (acyclicity asserted), then the minima child-first ----
        Array.Clear(_rColor, 0, n);
        int nOrd = 0;
        for (int root = 0; root < n; root++)
        {
            if (_rColor[root] != 0)
            {
                continue;
            }
            int sp = 0;
            _rStack[sp] = root;
            _rIter[sp] = _rChildStart[root];
            _rColor[root] = 1;
            sp++;
            while (sp > 0)
            {
                int v = _rStack[sp - 1];
                if (_rIter[sp - 1] < _rChildStart[v + 1])
                {
                    int c = _rChild[_rIter[sp - 1]++];
                    if (_rColor[c] == 1)
                    {
                        throw new InvalidOperationException($"calc: the map graph has a cycle through node {c}");
                    }
                    if (_rColor[c] == 0)
                    {
                        _rColor[c] = 1;
                        _rStack[sp] = c;
                        _rIter[sp] = _rChildStart[c];
                        sp++;
                    }
                    continue;
                }
                _rColor[v] = 2;
                _rOrder[nOrd++] = v;
                sp--;
            }
        }
        for (int oi = 0; oi < nOrd; oi++)
        {
            int v = _rOrder[oi];
            int type = _rType[v];
            bool rest = type == _cRest, shop = type == _cShop, elite = type == _cElite, fight = elite || type == _cMonster;
            int mBoss = RouteInf, mRest = RouteInf, mShop = RouteInf, mERest = RouteInf, mFRest = RouteInf, mEBoss = RouteInf, mFBoss = RouteInf;
            ulong lo = 0, hi = 0;
            for (int k = _rChildStart[v]; k < _rChildStart[v + 1]; k++)
            {
                int c = _rChild[k];
                mBoss = Math.Min(mBoss, _rBoss[c]);
                mRest = Math.Min(mRest, _rRest[c]);
                mShop = Math.Min(mShop, _rShop[c]);
                mERest = Math.Min(mERest, _rERest[c]);
                mFRest = Math.Min(mFRest, _rFRest[c]);
                mEBoss = Math.Min(mEBoss, _rEBoss[c]);
                mFBoss = Math.Min(mFBoss, _rFBoss[c]);
                lo |= _rReachLo[c];
                hi |= _rReachHi[c];
            }
            int ev = elite ? 1 : 0, fv = fight ? 1 : 0;
            // the SECOND_BOSS node is its own "boss" target (notes/calc/deviations.md D1)
            bool target = v == boss || v == second;
            _rBoss[v] = target ? 0 : RoutePlus(mBoss, 1);
            _rEBoss[v] = target ? 0 : RoutePlus(mEBoss, ev);
            _rFBoss[v] = target ? 0 : RoutePlus(mFBoss, fv);
            _rRest[v] = rest ? 0 : RoutePlus(mRest, 1);
            _rShop[v] = shop ? 0 : RoutePlus(mShop, 1);
            _rERest[v] = rest ? 0 : RoutePlus(mERest, ev);
            _rFRest[v] = rest ? 0 : RoutePlus(mFRest, fv);
            if (v < 64)
            {
                lo |= 1UL << v;
            }
            else
            {
                hi |= 1UL << (v - 64);
            }
            _rReachLo[v] = lo;
            _rReachHi[v] = hi;
        }
        // type masks over the non-boss nodes
        ulong restLo = 0, restHi = 0, shopLo = 0, shopHi = 0, eliteLo = 0, eliteHi = 0, unkLo = 0, unkHi = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == boss || i == second)
            {
                continue;
            }
            int type = _rType[i];
            ulong blo = i < 64 ? 1UL << i : 0, bhi = i < 64 ? 0 : 1UL << (i - 64);
            if (type == _cRest)
            {
                restLo |= blo;
                restHi |= bhi;
            }
            else if (type == _cShop)
            {
                shopLo |= blo;
                shopHi |= bhi;
            }
            else if (type == _cElite)
            {
                eliteLo |= blo;
                eliteHi |= bhi;
            }
            else if (type == _cUnknownNode)
            {
                unkLo |= blo;
                unkHi |= bhi;
            }
        }
        for (int i = 0; i < n; i++)
        {
            if (_w.Get(T.MapNodes, i, MapNodeC.State) != MapNodeState.Reachable)
            {
                continue;
            }
            if (_rBoss[i] >= RouteInf)
            {
                throw new InvalidOperationException($"calc: the BOSS node is not reachable from REACHABLE map node {i}");
            }
            Span<int> row = _w.AddCalcRow(FrameWriter.CalcRoute);
            row[RouteC.OwnerRow] = i;
            row[RouteC.RowsToBoss] = _rBoss[i];
            row[RouteC.RestDist] = RouteOut(_rRest[i]);
            row[RouteC.ShopDist] = RouteOut(_rShop[i]);
            row[RouteC.ElitesToRest] = RouteOut(_rERest[i]);
            row[RouteC.FightsToRest] = RouteOut(_rFRest[i]);
            row[RouteC.ElitesToBoss] = _rEBoss[i];
            row[RouteC.FightsToBoss] = _rFBoss[i];
            ulong lo = _rReachLo[i], hi = _rReachHi[i];
            row[RouteC.NRest] = BitOperations.PopCount(lo & restLo) + BitOperations.PopCount(hi & restHi);
            row[RouteC.NShop] = BitOperations.PopCount(lo & shopLo) + BitOperations.PopCount(hi & shopHi);
            row[RouteC.NElite] = BitOperations.PopCount(lo & eliteLo) + BitOperations.PopCount(hi & eliteHi);
            row[RouteC.NUnknown] = BitOperations.PopCount(lo & unkLo) + BitOperations.PopCount(hi & unkHi);
            Stats.CalcRouteRows++;
        }
    }

    private static int RoutePlus(int m, int add) => m >= RouteInf ? RouteInf : m + add;

    private static int RouteOut(int m) => m >= RouteInf ? -1 : m;
}
