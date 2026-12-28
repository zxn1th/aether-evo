using AetherEvo.Core;
using AetherEvo.Core.Mind;
using AetherEvo.Core.Planning;
using AetherEvo.Core.Store;

namespace AetherEvo.Service;

public sealed record Reminder(string Id, DateTimeOffset At, string Text, string Kind, string Lang);

/// <summary>Timers and reminders. They are saved, so one that came due while AETHER EVO was closed is still delivered, once, and said to be late.</summary>
public sealed class Reminders(Kernel k)
{
    readonly Lock _gate = new(); readonly SemaphoreSlim _wake = new(0, 1); DateTimeOffset? _next; bool _read;
    static Reminder Map(Row r) => new(r.Str("id"), r.Time("at"), r.Str("text"), r.Str("kind"), r.Str("lang"));
    public List<Reminder> Waiting() => k.Db.Query("SELECT * FROM reminders WHERE state='waiting' ORDER BY at", null, Map);
    void Signal() { try { _wake.Release(); } catch (SemaphoreFullException) { } }
    void Again() { lock (_gate) { _next = Waiting().FirstOrDefault()?.At; _read = true; } Signal(); }

    public Reminder Add(DateTimeOffset at, string text, string kind, string lang)
    {
        var r = new Reminder(Ids.New("rem"), at, text, kind, lang); k.Db.Exec("INSERT INTO reminders VALUES($Id,$At,$Text,$Kind,$Lang,'waiting',$now)", new { r.Id, r.At, r.Text, r.Kind, r.Lang, now = k.Clock.Now }); Again(); return r;
    }
    public bool Cancel(string id) { var n = k.Db.Exec("UPDATE reminders SET state='cancelled' WHERE id=$id AND state='waiting'", new { id }); Again(); return n > 0; }

    /// <summary>Sleeps until the next saved reminder is due, or until one is added or cancelled (at most 5 minutes to stay accurate across clock jumps).</summary>
    public async Task WaitUntilNext(CancellationToken c)
    {
        TimeSpan wait;
        lock (_gate)
        {
            if (!_read) { _next = Waiting().FirstOrDefault()?.At; _read = true; }
            if (_next == null) wait = TimeSpan.FromMinutes(5);
            else
            {
                var d = _next.Value - k.Clock.Now;
                wait = d <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : d > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : d;
            }
        }
        try { await _wake.WaitAsync(wait, c); } catch (OperationCanceledException) when (c.IsCancellationRequested) { throw; }
    }

    /// <summary>Wakes only when a reminder is due or changed.</summary>
    public async Task Due()
    {
        var now = k.Clock.Now;
        lock (_gate)
        {
            if (!_read) { _next = Waiting().FirstOrDefault()?.At; _read = true; }
            if (_next == null || _next > now) return;
        }
        // While recording or in privacy mode nothing may appear on screen. It waits, and is delivered as soon as that ends.
        if (k.Attention.Mode(k.Presence).Mode is Quiet.Recording or Quiet.Privacy) return;
        var due = Waiting().Where(x => x.At <= now).ToList();
        if (due.Count == 0) { Again(); return; }
        k.Db.Tx(() => { foreach (var d in due) k.Db.Exec("UPDATE reminders SET state='done' WHERE id=$Id", new { d.Id }); });
        Again();
        string Say(Reminder d) { var late = now - d.At > TimeSpan.FromMinutes(2) ? $" This was for {Phrase.Clock(d.At)}." : ""; return d.Lang == "hi" ? d.Kind == "timer" ? "समय पूरा हो गया।" + d.Text : $"याद दिला रहा हूँ: {d.Text}।" : d.Lang == "hinglish" ? d.Kind == "timer" ? "Time ho gaya. " + d.Text : $"Yaad dila raha hoon: {d.Text}." : (d.Kind == "timer" ? d.Text.Length > 0 ? $"Time's up: {d.Text}." : "Time's up." : d.Kind == "wake" ? $"Good morning. It's {Phrase.Clock(now)}." : $"Reminder: {d.Text}.") + late; }
        var text = string.Join(" ", due.Select(Say)).Trim(); k.Events.Publish("reminder.due", new { n = due.Count }); k.Sound("warn");
        k.Show(new("notice", [new Agenda([.. due.Take(5).Select(d => new AgendaItem(d.Text.Length > 0 ? d.Text : d.Kind == "wake" ? "Wake up" : "Timer finished", Phrase.Clock(d.At), now - d.At > TimeSpan.FromMinutes(2) ? "Came due while I was away" : null, "warn"))], due.All(d => d.Kind == "timer") ? "Timer" : "Reminder")], null, 45));
        if (k.Voice != null && k.Attention.Mode(k.Presence).Mode is not (Quiet.Meeting or Quiet.Gaming)) await k.Voice.Say(text, due[0].Lang);
    }
}
