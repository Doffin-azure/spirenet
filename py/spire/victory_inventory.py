from collections import Counter

from .schema import CardCol as C, G, ItemZone, RelicCol as R, SeatCol as S, Table, Zone


def terminal_inventory(frame, vocab):
    # 只读取终局永久牌组；不把手牌、消耗牌或奖励候选当作牌组。
    if frame is None or not frame.is_terminal:
        return {"status": "unavailable", "reason": "no_terminal_frame", "players": []}
    cards, relics, seats = frame.table(Table.CARDS), frame.table(Table.RELICS), frame.table(Table.SEATS)
    players = []
    for seat in seats:
        sid = int(seat[S.SEAT])
        deck = Counter()
        for card in cards:
            if card[C.ZONE] == Zone.DECK and card[C.SEAT] == sid:
                key = (int(card[C.CARD_ID]), int(card[C.UPGRADE_LEVEL]),
                       int(card[C.ENCHANT_ID]), int(card[C.ENCHANT_AMOUNT]))
                deck[key] += int(card[C.COUNT])
        card_rows = [dict(id=cid, name=vocab.name("card", cid), upgrade=upgrade, count=count,
                          enchant_id=enchant, enchant_amount=amount)
                     for (cid, upgrade, enchant, amount), count in sorted(deck.items())]
        owned = [dict(id=int(r[R.RELIC_ID]), name=vocab.name("relic", int(r[R.RELIC_ID])),
                      position=int(r[R.POS]), counter=int(r[R.COUNTER]))
                 for r in relics if r[R.SEAT] == sid and r[R.ZONE] == ItemZone.OWNED]
        expected = int(seat[S.DECK_COUNT])
        complete = sum(c["count"] for c in card_rows) == expected
        players.append(dict(seat=sid, character=vocab.name("character", int(seat[S.CHARACTER_ID])),
                            deck_count=expected, deck_complete=complete, cards=card_rows, relics=owned))
    return dict(status="complete" if players and all(p["deck_complete"] for p in players) else "unavailable",
                reason="" if players and all(p["deck_complete"] for p in players) else "terminal_deck_missing",
                step=int(frame.step_id), floor=int(frame.glob[G.TOTAL_FLOOR]), players=players)
