using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using SpireHost.Driver;

namespace SpireHost.Obs;

// 只读订阅游戏历史，保留自动行动和战斗结束前的最后一条记录。
public sealed class CombatOutcomes : IRunLifecycle
{
    public string Name => "obs:combat-outcomes";
    public static int Damage { get; private set; }
    public static int Block { get; private set; }
    public static int Draw { get; private set; }
    public static int Round { get; private set; }
    private CombatHistory? _history;
    private int _read;

    public void OnRunSetUp(RunContext ctx)
    {
        Damage = Block = Draw = Round = _read = 0;
        _history = CombatManager.Instance.History;
        _history.Changed += Changed;
    }

    public void OnRoomEntered(RunContext ctx) { }

    public void OnEpisodeEnd(RunContext ctx)
    {
        if (_history != null) _history.Changed -= Changed;
        _history = null;
    }

    private void Changed()
    {
        var entries = _history!._entries;
        if (entries.Count == 0) { _read = 0; return; }
        for (; _read < entries.Count; _read++)
        {
            var e = entries[_read];
            Round = e.RoundNumber;
            switch (e)
            {
                case DamageReceivedEntry d when d.Receiver.IsEnemy:
                    Damage = checked(Damage + Math.Max(0, d.Result.UnblockedDamage));
                    break;
                case BlockGainedEntry b when b.Receiver.IsPlayer:
                    Block = checked(Block + Math.Max(0, b.Amount));
                    break;
                case CardDrawnEntry d when d.Actor.IsPlayer:
                    Draw = checked(Draw + 1);
                    break;
            }
        }
    }
}
