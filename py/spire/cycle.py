"""Room-local bans on actions observed to close a public, deterministic menu cycle."""
from __future__ import annotations

from dataclasses import dataclass
from hashlib import sha256
from struct import Struct
from typing import Sequence

import numpy as np

from .proto import Frame
from .removal import RemovalRule, is_removal_prompt
from .rules import RULES_MODES
from .schema import (ActionCol, CardSelectSub, G, ItemZone, Kind, OptionCol, OptionFlag, OptionKind, PotionCol,
                     RelicCol, SeatCol, Table, Verb)
from .tokenize import CYCLE_BAN_SLOTS, Sample
from .vocab import Vocab


# Relics whose deck-addition hooks trigger on card rewards (must be claimed before opening a card reward):
#   BOOK_OF_FIVE_RINGS: "Every 5 cards you add to your Deck, heal 20 HP."
#   LUCKY_FYSH:         "Whenever you add a card to your Deck, gain 15 Gold."
#   MOLTEN_EGG:         "Whenever you add an Attack card to your Deck, Upgrade it."
#   TOXIC_EGG:          "Whenever you add a Skill into your Deck, Upgrade it."
#   FROZEN_EGG:         "Whenever you add a Power into your Deck, Upgrade it."
#   FRESNEL_LENS:       "Whenever you add a card that gains Block to your Deck, Enchant it with Nimble 2."
REWARD_RELIC_BEFORE_CARD_NAMES: tuple[str, ...] = (
    "BOOK_OF_FIVE_RINGS",
    "LUCKY_FYSH",
    "MOLTEN_EGG",
    "TOXIC_EGG",
    "FROZEN_EGG",
    "FRESNEL_LENS",
)
_REWARD_CARD_TYPE_NAMES: tuple[str, ...] = ("Card", "SpecialCard")
_REWARD_RELIC_TYPE_NAME: str = "Relic"


def reward_relic_before_card_ids(vocab: Vocab | None) -> tuple[frozenset[int], frozenset[int], int]:
    """Return ``(target_relic_ids, card_reward_key_ids, relic_reward_key_id)`` from ``vocab``."""
    if vocab is None:
        return frozenset(), frozenset(), -1
    relic_ids: frozenset[int] = frozenset()
    if "relic" in vocab.categories:
        ridx = vocab["relic"].index
        relic_ids = frozenset(ridx[n] for n in REWARD_RELIC_BEFORE_CARD_NAMES if n in ridx)
    card_keys: frozenset[int] = frozenset()
    relic_key = -1
    if "enum:RewardType" in vocab.categories:
        kidx = vocab["enum:RewardType"].index
        card_keys = frozenset(kidx[n] for n in _REWARD_CARD_TYPE_NAMES if n in kidx)
        relic_key = kidx.get(_REWARD_RELIC_TYPE_NAME, -1)
    return relic_ids, card_keys, relic_key


def reward_relic_before_card_rows(
    frame: Frame,
    target_relic_ids: frozenset[int],
    card_reward_keys: frozenset[int],
    relic_reward_key: int = -1,
    excluded: Sequence[int] = (),
) -> list[int]:
    """Legal ``Kind.REWARD`` card-reward action rows to mask while a target relic is unclaimed.

    Returns ``[]`` unless ``frame`` is a ``Kind.REWARD`` screen with at least one legal (not in
    ``excluded``) ``CHOOSE_OPTION`` action claiming an unclaimed ``REWARD_ITEM`` relic in
    ``target_relic_ids`` (``ItemZone.OFFER``, neither locked nor chosen) AND masking all remaining
    legal card-reward actions (``RewardType.Card`` / ``RewardType.SpecialCard``) leaves at least
    one legal action unmasked.
    """
    if not target_relic_ids or not card_reward_keys:
        return []
    if int(frame.gvals[G.KIND]) != int(Kind.REWARD):
        return []
    n_act = frame.n_actions
    if n_act <= 1:
        return []
    opts = frame.table(Table.OPTIONS)
    relics = frame.table(Table.RELICS)
    if len(opts) == 0 or len(relics) == 0:
        return []

    excluded_set = frozenset(int(a) for a in excluded if 0 <= int(a) < n_act) if excluded else frozenset()
    remaining_before = n_act - len(excluded_set)
    if remaining_before <= 1:
        return []

    acts = frame.actions
    n_opts = len(opts)
    n_relics = len(relics)
    opt_reward_item = int(OptionKind.REWARD_ITEM)
    t_options = int(Table.OPTIONS)
    t_relics = int(Table.RELICS)
    v_choose = int(Verb.CHOOSE_OPTION)
    z_offer = int(ItemZone.OFFER)
    blocked_flags = int(OptionFlag.LOCKED | OptionFlag.WAS_CHOSEN)

    has_target_relic = False
    card_rows: list[int] = []
    for a in range(n_act):
        if a in excluded_set:
            continue
        if int(acts[a, ActionCol.VERB]) != v_choose or int(acts[a, ActionCol.SRC_TABLE]) != t_options:
            continue
        oi = int(acts[a, ActionCol.SRC_ROW])
        if not (0 <= oi < n_opts):
            continue
        if int(opts[oi, OptionCol.KIND]) != opt_reward_item:
            continue
        if int(opts[oi, OptionCol.FLAGS]) & blocked_flags:
            continue
        key = int(opts[oi, OptionCol.KEY_ID])
        if key in card_reward_keys:
            card_rows.append(a)
        elif (relic_reward_key < 0 or key == relic_reward_key) and int(opts[oi, OptionCol.REF_TABLE]) == t_relics:
            ri = int(opts[oi, OptionCol.REF_ROW])
            if (
                0 <= ri < n_relics
                and int(relics[ri, RelicCol.ZONE]) == z_offer
                and int(relics[ri, RelicCol.RELIC_ID]) in target_relic_ids
            ):
                has_target_relic = True

    if not has_target_relic or not card_rows or len(card_rows) >= remaining_before:
        return []
    return card_rows


_POTION_GAIN_ALWAYS_KINDS = frozenset((int(Kind.COMBAT), int(Kind.EVENT)))
_POTION_GAIN_IF_OFFER_KINDS = frozenset((int(Kind.REWARD), int(Kind.SHOP)))
# Relics that can legitimately reward discarding a potion even outside potion-offer screens:
#   BELT_BUCKLE:    "+Dexterity while you have no Potions"
#   DELICATE_FROND: "At the start of each combat, fill all empty potion slots with random Potions"
#   PETRIFIED_TOAD: "At the start of each combat, procure a Potion-Shaped Rock"
#   TINY_MAILBOX:   "Whenever you Rest, procure 2 random Potions" (exempt at REST)
_POTION_DISCARD_EXEMPT_ALL = ("BELT_BUCKLE", "DELICATE_FROND", "PETRIFIED_TOAD")
_POTION_DISCARD_EXEMPT_REST = ("TINY_MAILBOX",)


def potion_discard_exempt_relic_ids(vocab: Vocab | None) -> tuple[frozenset[int], frozenset[int]]:
    """Return ``(always_exempt_relic_ids, rest_exempt_relic_ids)`` from ``vocab``."""
    if vocab is None or "relic" not in vocab.categories:
        return frozenset(), frozenset()
    idx = vocab["relic"].index
    always = frozenset(idx[n] for n in _POTION_DISCARD_EXEMPT_ALL if n in idx)
    rest = frozenset(idx[n] for n in _POTION_DISCARD_EXEMPT_REST if n in idx)
    return always, rest


def is_dominated_potion_discard(
    frame: Frame,
    exempt_always: frozenset[int] = frozenset(),
    exempt_rest: frozenset[int] = frozenset(),
) -> bool:
    """True iff ``Verb.DISCARD_POTION`` is strictly dominated on ``frame``.

    Note: throwing FOUL_POTION at the Merchant for Gold uses ``Verb.USE_POTION``, never
    ``Verb.DISCARD_POTION``. Relics that genuinely reward empty potion slots or trigger
    potion grants on Rest/Combat start (BELT_BUCKLE, DELICATE_FROND, PETRIFIED_TOAD,
    TINY_MAILBOX at REST) are explicitly exempted when their vocab ids are supplied.
    """
    g = frame.gvals
    kind = int(g[int(G.KIND)])
    seat_idx = int(g[int(G.ACTING_SEAT)])
    seats = frame.table(Table.SEATS)
    if len(seats) == 0:
        return False
    if exempt_always or (exempt_rest and kind == int(Kind.REST)):
        relics = frame.table(Table.RELICS)
        if len(relics) > 0:
            for r in range(len(relics)):
                if int(relics[r, int(RelicCol.ZONE)]) == int(ItemZone.OWNED) and int(relics[r, int(RelicCol.SEAT)]) == seat_idx:
                    rid = int(relics[r, int(RelicCol.RELIC_ID)])
                    if rid in exempt_always or (kind == int(Kind.REST) and rid in exempt_rest):
                        return False
    srow = seats[min(seat_idx, len(seats) - 1)]
    slots = int(srow[int(SeatCol.POTION_SLOTS)])
    pots = frame.table(Table.POTIONS)
    owned = 0
    has_offer_potion = False
    if len(pots) > 0:
        zones = pots[:, int(PotionCol.ZONE)]
        p_seats = pots[:, int(PotionCol.SEAT)]
        owned = int(((zones == int(ItemZone.OWNED)) & (p_seats == seat_idx)).sum())
        has_offer_potion = bool((zones == int(ItemZone.OFFER)).any())
    if owned < slots:
        return True
    if kind in _POTION_GAIN_ALWAYS_KINDS:
        return False
    if kind in _POTION_GAIN_IF_OFFER_KINDS:
        if has_offer_potion:
            return False
        opts = frame.table(Table.OPTIONS)
        if len(opts) > 0 and bool((opts[:, int(OptionCol.REF_TABLE)] == int(Table.POTIONS)).any()):
            return False
        return True
    return True


# EVENT joined the scope on 2026-11-15: Trial's DOUBLE_DOWN opens the abandon-run popup, the host offers only
# NO there (auto-advanced) and the REJECT page returns unchanged with DOUBLE_DOWN still enabled. The policy
# repeated it to the 30,000-decision cap in 64 episodes within 42 minutes of run l1-third.
MENU_KINDS = frozenset((Kind.REWARD, Kind.CARD_REWARD, Kind.CARD_SELECT, Kind.CONFIRM,
                       Kind.BUNDLE, Kind.SHOP, Kind.REST, Kind.MAP, Kind.TREASURE, Kind.EVENT))
# Card prompts a seat opens on purpose and can only leave without progress through CANCEL. Measured on 2026-11-16
# (notes/audit/strategy-audit.md, 520 greedy 4-seat games): the policy chose SMITH, picked a card and then CANCELled
# at 2,530 of 2,530 confirm steps - 0 upgrades in 16,304 rest visits - and the returning rest screen got SMITH
# cycle-banned, so it healed. With ``commit_select`` the CANCEL rows of these prompts are masked: choosing SMITH is
# the decision. Removal and transform prompts are left out on purpose: there the policy still picks its best card.
COMMIT_SUBS = frozenset((CardSelectSub.DECK_UPGRADE, CardSelectSub.DECK_ENCHANT))
# ``removal_rule`` (notes/solo/removal-spec.md): an out-of-combat DECK_REMOVAL prompt keeps exactly ONE legal row,
# the rule's (spire.removal). Six ban slots cannot hold the complement, so the slots carry it as one negative entry:
# slot 0 = -(row + 1), the other slots 0 = "only this row is legal" (model.py and UniformPolicy decode it).
_COUNTS = Struct("<4I")


def state_key(sample: Sample) -> bytes:
    """Hash the complete tokenized policy input, excluding its history side record.

    Counts fix entity-array lengths; raw width and conditioning length are fixed
    by the tokenizer. Edges are the sole remaining variable-length byte region.
    Hash updates consume the arrays' buffers without allocating their byte copies.
    """
    key = sha256()
    key.update(_COUNTS.pack(*sample.counts))
    for array in (sample.types, sample.raw, sample.rel, sample.edges, sample.cond):
        key.update(array.data)
    return key.digest()


@dataclass(frozen=True)
class CycleStatus:
    banned: bool = False
    all_banned: bool = False
    capacity_hits: int = 0
    removal_rule: bool = False  # the removal rule fixed this decision (one legal row)
    reward_relic_mask: bool = False  # reward relic-before-card mask applied on Kind.REWARD


_CLEAR = CycleStatus()


class CycleBan:
    """Observe before inference; record exactly one selected action afterwards.

    The unresolved path has unique keys. Returning to a path key bans the action
    that left that position, then removes the closed suffix. Bans persist for
    their exact state until the room/episode changes. COMBAT, CRYSTAL and every
    in-combat decision break the path: their hidden progress need not be visible.
    The public Architect dialogue identity also breaks the path on selection.
    ``commit_select`` adds the CANCEL rows of the prompts in ``COMMIT_SUBS`` to the mask (they come first).
    ``removal`` (the removal rule) replaces the mask of a removal prompt by its one legal row: ``active_bans`` then
    holds every other row, ``rule_row`` / ``rule_class`` the rule's row and the class of its card (None = CONFIRM).
    ``mode`` (``TokenizerConfig.rules_mode``, spire.rules): "mask" and "teach" as above; in "free" a removal prompt
    bans only its cycle rows (slots 1.. after the rule's slot 0; ``active_bans`` = those rows), and a removal prompt
    whose rule row closed a loop of it is an ordinary prompt (no slot 0, ``rule_row`` None).
    ``mask_reward_relic_before_card`` masks ``Kind.REWARD`` card-reward actions while any card-add-hook relic
    (``REWARD_RELIC_BEFORE_CARD_NAMES``) is unclaimed on that screen (passing through unmasked if no other legal
    action would remain).
    """

    def __init__(self, vocab: Vocab, *, commit_select: bool = False, removal: RemovalRule | None = None,
                 mode: str = "mask", mask_dominated_potion_discard: bool = False,
                 mask_reward_relic_before_card: bool = False) -> None:
        assert mode in RULES_MODES, mode
        self.vocab = vocab
        self.commit_select = commit_select
        self.removal = removal
        self.mode = mode
        self.mask_dominated_potion_discard = mask_dominated_potion_discard
        self.mask_reward_relic_before_card = mask_reward_relic_before_card
        self._pot_exempt_always, self._pot_exempt_rest = potion_discard_exempt_relic_ids(vocab)
        self._rew_target_relics, self._rew_card_keys, self._rew_relic_key = reward_relic_before_card_ids(vocab)
        self.clear()

    def clear(self) -> None:
        self.room: tuple[int, ...] | None = None
        self.observed: tuple[int, int] | None = None
        self.path: list[tuple[bytes, int]] = []
        self.positions: dict[bytes, int] = {}
        self.bans: dict[bytes, list[int]] = {}
        self.key: bytes | None = None
        self.active_bans: tuple[int, ...] = ()
        self.status = _CLEAR
        self.rule_row: int | None = None
        self.rule_class: str | None = None
        self.extra_bans_applied: tuple[int, ...] = ()
        self.extra_ban_capacity_hits: int = 0
        self.reward_relic_bans_applied: tuple[int, ...] = ()

    def fork(self) -> "CycleBan":
        """An independent tracker in this one's state between two decisions (a fork child of the game, practice
        fights). The removal rule is stateless (shared); its last row / class are copied."""
        assert self.observed is None, "fork between record() and observe()"
        other = CycleBan(self.vocab, commit_select=self.commit_select, removal=self.removal, mode=self.mode,
                         mask_dominated_potion_discard=self.mask_dominated_potion_discard,
                         mask_reward_relic_before_card=self.mask_reward_relic_before_card)
        other.room = self.room
        other.path = list(self.path)
        other.positions = dict(self.positions)
        other.bans = {key: list(banned) for key, banned in self.bans.items()}
        other.key = self.key
        other.active_bans = self.active_bans
        other.status = self.status
        other.rule_row = self.rule_row
        other.rule_class = self.rule_class
        other.extra_bans_applied = self.extra_bans_applied
        other.extra_ban_capacity_hits = self.extra_ban_capacity_hits
        other.reward_relic_bans_applied = self.reward_relic_bans_applied
        assert set(vars(other)) == set(vars(self)), "CycleBan.fork misses a field"
        return other

    def observe(self, frame: Frame, sample: Sample, *, extra_bans: Sequence[int] = ()) -> CycleStatus:
        assert self.observed is None, "record the selected action before observing again"
        g = frame.gvals
        room = (frame.episode_id, g[G.ACT_INDEX], g[G.TOTAL_FLOOR], g[G.CUR_ROW],
                g[G.CUR_COL], g[G.ROOM_TYPE])
        if room != self.room:
            self.clear()
            self.room = room
        self.observed = (frame.episode_id, frame.step_id)
        self.active_bans = ()
        self.status = _CLEAR
        self.rule_row = self.rule_class = None
        self.extra_bans_applied = ()
        self.extra_ban_capacity_hits = 0
        self.reward_relic_bans_applied = ()
        sample.history[-CYCLE_BAN_SLOTS:] = 0
        # The v0.113 driver audit permits auto gaps (including AutoGold); their kinds are not in the frame.
        # Equal inputs alone are insufficient: record() breaks paths at the known aliased dialogue below.
        if g[G.KIND] not in MENU_KINDS or g[G.IN_COMBAT]:
            self.path.clear()
            self.positions.clear()
            self.key = None
            if self.mask_dominated_potion_discard:
                pot_bans = self._dominated_potion_discard_rows(frame)[:CYCLE_BAN_SLOTS]
                if pot_bans and len(pot_bans) < sample.n_actions:
                    self.active_bans = tuple(pot_bans)
                    slots = sample.history[-CYCLE_BAN_SLOTS:]
                    slots[:len(pot_bans)] = [action + 1 for action in pot_bans]
                    self.status = CycleStatus(True, False, 0)
            return self.status

        self.key = key = state_key(sample)
        index = self.positions.get(key)
        capacity_hits = 0
        if index is not None:
            action = self.path[index][1]
            banned = self.bans.setdefault(key, [])
            if action not in banned:
                if len(banned) < CYCLE_BAN_SLOTS:
                    assert action < 32767, "cycle action index exceeds the int16 side record"
                    banned.append(action)
                else:
                    capacity_hits = 1
            for old_key, _ in self.path[index:]:
                del self.positions[old_key]
            del self.path[index:]

        banned = self.bans.get(key, [])
        assert all(0 <= action < sample.n_actions for action in banned)
        pot_bans = self._dominated_potion_discard_rows(frame) if self.mask_dominated_potion_discard else []
        if self.removal is not None and is_removal_prompt(frame) and self.mode == "free":
            row, cls = self.removal.choose(frame)
            if row not in banned:  # else: the rule's row closed a loop of this prompt, an ordinary prompt below
                merged = [action for action in (*banned, *pot_bans) if action != row]
                merged = list(dict.fromkeys(merged))[:CYCLE_BAN_SLOTS - 1]
                self.rule_row, self.rule_class = row, cls
                self.active_bans = tuple(merged)
                slots = sample.history[-CYCLE_BAN_SLOTS:]
                slots[0] = -(row + 1)
                slots[1:1 + len(merged)] = [action + 1 for action in merged]
                self.status = CycleStatus(bool(merged), False, capacity_hits, removal_rule=True)
                return self.status
        elif self.removal is not None and is_removal_prompt(frame):
            row, cls = self.removal.choose(frame)
            assert row not in banned, "the removal rule's row is cycle-banned"
            self.rule_row, self.rule_class = row, cls
            self.active_bans = tuple(a for a in range(sample.n_actions) if a != row)
            sample.history[-CYCLE_BAN_SLOTS] = -(row + 1)
            self.status = CycleStatus(capacity_hits=capacity_hits, removal_rule=True)
            return self.status
        # Priority: (1) commit_select CANCEL rows, (2) true cycle-loop bans, (3) extra_bans (e.g. ban-mode
        # plans), (4) reward relic-before-card bans (Kind.REWARD), (5) dominated DISCARD_POTION. Lower-priority
        # bans MUST NEVER evict higher-priority bans out of CYCLE_BAN_SLOTS or leave zero legal actions.
        core: list[int] = []
        if self.commit_select:
            core.extend(self._cancel_rows(frame))
        core.extend(a for a in banned if a not in core)
        core = core[:CYCLE_BAN_SLOTS]
        all_banned = bool(core) and len(core) == sample.n_actions
        extra_applied: list[int] = []
        extra_cap_hits = 0
        if extra_bans and not all_banned:
            cands = list(dict.fromkeys(
                int(a) for a in extra_bans if 0 <= int(a) < sample.n_actions and int(a) not in core
            ))
            if cands and len(core) + len(cands) < sample.n_actions:
                rem = max(0, CYCLE_BAN_SLOTS - len(core))
                extra_applied = cands[:rem]
                extra_cap_hits = len(cands) - len(extra_applied)
        merged = list(core) + extra_applied
        rew_applied: list[int] = []
        if self.mask_reward_relic_before_card and not all_banned:
            rew_bans = self._reward_relic_before_card_rows(frame, excluded=merged)
            rew_cands = [a for a in rew_bans if a not in merged]
            if rew_cands and len(merged) + len(rew_cands) < sample.n_actions:
                rem = max(0, CYCLE_BAN_SLOTS - len(merged))
                rew_applied = rew_cands[:rem]
                merged.extend(rew_applied)
        pot_cap = min(CYCLE_BAN_SLOTS, max(0, sample.n_actions - 1))
        if pot_bans and len(merged) < pot_cap:
            for a in pot_bans:
                if a not in merged and len(merged) < pot_cap:
                    merged.append(a)
        has_cycle_or_pot = bool(core) or (len(merged) > len(core) + len(extra_applied))
        if merged and not all_banned:
            self.active_bans = tuple(merged)
            slots = sample.history[-CYCLE_BAN_SLOTS:]
            slots[:len(merged)] = [action + 1 for action in merged]
        if has_cycle_or_pot or capacity_hits:
            self.status = CycleStatus(
                has_cycle_or_pot and not all_banned,
                all_banned,
                capacity_hits,
                reward_relic_mask=bool(rew_applied) and not all_banned,
            )
        self.extra_bans_applied = tuple(extra_applied)
        self.extra_ban_capacity_hits = extra_cap_hits
        self.reward_relic_bans_applied = tuple(rew_applied)
        return self.status

    def record(self, frame: Frame, action: int) -> None:
        assert self.observed == (frame.episode_id, frame.step_id)
        assert 0 <= action < frame.n_actions
        assert action not in self.active_bans, "policy selected a cycle-banned action"
        if self._advances_architect_dialogue(frame, action):
            # TheArchitect.cs:336,344-357 advances CurrentLineIndex while retaining PROCEED.description;
            # host/SpireHost.Obs/Vocab/VocabExport.cs:82-85 folds every line to THE_ARCHITECT.dialogue.
            # A held potion adds DISCARD (Driver.Rooms/Potions.cs:109), making equal-looking lines policy
            # decisions. This is finite progress toward WinRun, not a cycle. Break the whole open path
            # so an ancestor cannot be banned across that hidden progress either.
            self.path.clear()
            self.positions.clear()
            self.key = None
        if self.key is not None:
            assert self.key not in self.positions
            self.positions[self.key] = len(self.path)
            self.path.append((self.key, action))
        self.observed = None

    @staticmethod
    def _cancel_rows(frame: Frame) -> list[int]:
        """CANCEL rows of an upgrade / enchant prompt that offers anything else (observe() excludes combat)."""
        g = frame.gvals
        if g[G.KIND] != Kind.CARD_SELECT or g[G.KIND_SUB] not in COMMIT_SUBS:
            return []
        rows = [int(row) for row in np.flatnonzero(frame.actions[:, ActionCol.VERB] == Verb.CANCEL)]
        assert len(rows) <= 1, "a card prompt has one CANCEL"
        return rows if len(rows) < frame.n_actions else []

    def _dominated_potion_discard_rows(self, frame: Frame) -> list[int]:
        """Strictly-dominated DISCARD_POTION rows when at least one non-discard action exists."""
        if not is_dominated_potion_discard(frame, self._pot_exempt_always, self._pot_exempt_rest):
            return []
        rows = [int(row) for row in np.flatnonzero(frame.actions[:, ActionCol.VERB] == Verb.DISCARD_POTION)]
        return rows if rows and len(rows) < frame.n_actions else []

    def _reward_relic_before_card_rows(self, frame: Frame, *, excluded: Sequence[int] = ()) -> list[int]:
        """Card-reward rows on Kind.REWARD when an unclaimed target relic can be claimed first."""
        return reward_relic_before_card_rows(
            frame,
            self._rew_target_relics,
            self._rew_card_keys,
            self._rew_relic_key,
            excluded=excluded,
        )

    def _advances_architect_dialogue(self, frame: Frame, action: int) -> bool:
        if (frame.kind != Kind.EVENT
                or self.vocab.name("event", frame.gvals[G.EVENT_ID]) != "THE_ARCHITECT"):
            return False
        row = frame.actions[action]
        if row[ActionCol.VERB] != Verb.CHOOSE_OPTION or row[ActionCol.SRC_TABLE] != Table.OPTIONS:
            return False
        option = frame.table(Table.OPTIONS)[row[ActionCol.SRC_ROW]]
        return (option[OptionCol.KIND] == OptionKind.EVENT_OPTION
                and self.vocab.name("event_option_key", int(option[OptionCol.KEY_ID])) == "THE_ARCHITECT.dialogue")
