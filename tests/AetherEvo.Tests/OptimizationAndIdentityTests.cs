using AetherEvo.Core;
using AetherEvo.Core.Guardian;
using AetherEvo.Core.Mind;
using AetherEvo.Core.Planning;
using AetherEvo.Core.Store;
using AetherEvo.Service;

namespace AetherEvo.Tests;

public class OptimizationAndIdentityTests
{
    [Fact]
    public void Identity_uses_AETHER_EVO_Zenith_and_Aurvyn_Model()
    {
        Assert.Equal("AETHER EVO", Identity.Product);
        Assert.Equal("Zenith", Identity.Owner);
        Assert.Equal("Zenith", Identity.Company);
        Assert.Equal("Aurvyn Model", Identity.PoweredBy);
        Assert.Equal("Aurvyn Model", Identity.ModelAttribution);
        Assert.Equal("Owned by Zenith · Powered by Aurvyn Model", Identity.OwnershipLine);
        Assert.Contains("AETHER-EVO", Identity.UserAgent);
    }

    [Theory]
    [InlineData("who owns you", "identity")]
    [InlineData("who is your owner?", "identity")]
    [InlineData("who owns aether evo", "identity")]
    [InlineData("who powers you", "identity")]
    [InlineData("which company powers you", "identity")]
    [InlineData("what model are you", "identity")]
    [InlineData("what is your model name", "identity")]
    [InlineData("what's your model name?", "identity")]
    [InlineData("model name", "identity")]
    [InlineData("are you powered by someone else", "identity")]
    [InlineData("tumhara malik kaun hai", "identity")]
    [InlineData("tumhara model name kya hai", "identity")]
    [InlineData("तुम्हारा मालिक कौन है", "identity")]
    [InlineData("तुम्हारा मॉडल नाम क्या है", "identity")]
    [InlineData("what's my battery", "battery")]
    [InlineData("battery level", "battery")]
    [InlineData("battery kitni hai", "battery")]
    [InlineData("is my laptop charging?", "battery")]
    [InlineData("बैटरी कितनी है", "battery")]
    public void Router_matches_identity_and_battery_fast_paths(string said, string expected)
    {
        var intent = Router.Read(said);
        Assert.NotNull(intent);
        Assert.Equal(expected, intent!.Name);
    }

    [Theory]
    [InlineData("who is the founder of Apple", "knowledge")]
    [InlineData("tell me about Elon Musk", "knowledge")]
    public void Identity_intent_does_not_collide_with_general_knowledge(string said, string expected)
    {
        var intent = Router.Read(said);
        Assert.NotNull(intent);
        Assert.Equal(expected, intent!.Name);
    }

    [Fact]
    public void Identity_and_battery_can_be_chained()
    {
        var steps = Router.Several("who owns you and then what is my battery");
        Assert.NotNull(steps);
        Assert.Equal(2, steps!.Length);
    }

    [Fact]
    public void Settings_cache_stays_consistent_across_set_all_and_invalidate()
    {
        using var r = new Rig();
        Assert.Null(r.Settings.Get("test.key"));
        r.Settings.Set("test.key", "one", Origin.Owner);
        Assert.Equal("one", r.Settings.Get("test.key"));

        // Mutating the dictionary returned by All() must not corrupt the cached snapshot.
        var copy = r.Settings.All();
        copy["test.key"] = "mutated";
        Assert.Equal("one", r.Settings.Get("test.key"));

        // Direct SQL write becomes visible after explicit Invalidate().
        r.Db.Exec("UPDATE settings SET value='two' WHERE key='test.key'");
        Assert.Equal("one", r.Settings.Get("test.key"));
        r.Settings.Invalidate();
        Assert.Equal("two", r.Settings.Get("test.key"));
    }

    [Fact]
    public void Memory_search_filters_stopwords_and_joins_entities()
    {
        using var r = new Rig();
        var e = r.Memory.Entity("project", "Aether Evo Engine");
        r.Memory.Learn(e.Id, "owner", "AETHER EVO", Certainty.Confirmed, 1, Origin.Owner, "owner");

        var hits = r.Memory.Search("what is the aether evo engine");
        Assert.NotEmpty(hits);
        Assert.Equal("Aether Evo Engine", hits[0].Entity.Name);
        Assert.Equal("AETHER EVO", hits[0].Fact.Value);
    }

    [Fact]
    public async Task Ledger_chain_hash_matches_legacy_formula()
    {
        using var r = new Rig();
        await r.Guardian.Run(new("app.launch", new { app = "notepad" }, Origin.Owner, "test", "open notepad"), "open", _ => Task.FromResult(new Outcome(true, "opened", true)));
        Assert.Null(r.Guardian.VerifyLedger());

        // Recompute sequence 1 using the exact legacy formula to guarantee backward compatibility.
        var row = r.Db.Query("SELECT prev,hash,action,at,phase,capability,origin,trigger,objective,detail FROM ledger WHERE seq=1", null, x => (
            Prev: x.Str("prev"), Hash: x.Str("hash"), Action: x.Str("action"), At: x.Int("at"),
            Phase: x.Str("phase"), Cap: x.Str("capability"), Origin: x.Str("origin"),
            Trigger: x.Str("trigger"), Objective: x.Str("objective"), Detail: x.Str("detail"))).Single();
        static string Legacy(string prev, params object[] parts) => Ids.Hash(prev + "\n" + string.Join("\n", parts.Select(p => Ids.Hash(p.ToString()!))));
        Assert.Equal(Legacy(row.Prev, row.Action, row.At, row.Phase, row.Cap, row.Origin, row.Trigger, row.Objective, row.Detail), row.Hash);
    }

    [Fact]
    public void WorkTime_handles_unsorted_busy_spans_and_topological_planner_orders_deps()
    {
        using var r = new Rig();
        var lateBusy = new Core.Planning.Span(r.At(18, 19), r.At(18, 20));
        var earlyBusy = new Core.Planning.Span(r.At(18, 16), r.At(18, 17));
        var wt = new WorkTime(Routine.From(r.Settings), [lateBusy, earlyBusy]);

        var t1 = r.Work.Add("Step 1", minutes: 60, weight: 3);
        var t2 = r.Work.Add("Step 2", minutes: 60, weight: 3);
        r.Work.Need(t2.Id, t1.Id);

        var plan = Planner.Make(r.Clock.Now, r.Work.All(), r.Work.Deps(), wt);
        var o1 = plan.For(t1.Id)!;
        var b2Start = plan.Blocks.Where(b => b.Task == t2.Id).Min(b => b.Start);
        Assert.True(o1.Finish <= b2Start);
        Assert.DoesNotContain(plan.Blocks, b => (b.Start < lateBusy.End && b.End > lateBusy.Start) || (b.Start < earlyBusy.End && b.End > earlyBusy.Start));
    }

    [Fact]
    public void Briefing_handles_empty_address_safely()
    {
        using var r = new Rig();
        r.Settings.Set("address", "", Origin.Owner);
        var b = new Briefer(r.Settings, r.Db, r.Clock);
        r.Work.StartVideo("Demo", r.At(20, 18), sponsored: true);
        var p = r.Plan();
        var issues = new Predictor(r.Memory).Look(p, [], [], new());
        var s = b.Start(p, issues, null, null);
        Assert.NotEmpty(s.Spoken);
    }

    [Fact]
    public async Task Assistant_identity_fast_path_reports_owner_and_model()
    {
        using var r = new Rig();
        var dir = Path.Combine(Path.GetTempPath(), "aether-evo-id-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var k = new Kernel(dir, r.Clock);
            var reply = await k.Assistant.Ask("who owns you", "typed", false);
            Assert.Equal("identity", reply.Intent);
            Assert.Contains("AETHER EVO", reply.Text);
            Assert.Contains("Zenith", reply.Text);
            Assert.Contains("Aurvyn Model", reply.Text);
            var facts = reply.Scene!.Parts.OfType<Facts>().Single().Items;
            Assert.Contains(facts, f => f.Label == "Owner" && f.Value == "Zenith");
            Assert.Contains(facts, f => f.Label == "Model" && f.Value == "Aurvyn Model");

            var modelReply = await k.Assistant.Ask("what is your model name", "typed", false);
            Assert.Equal("identity", modelReply.Intent);
            Assert.Contains("Aurvyn Model", modelReply.Text);
            Assert.Contains("Zenith", modelReply.Text);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Usage_RequestsTotal_filters_by_provider_set()
    {
        using var r = new Rig();
        var usage = new Usage(r.Db, r.Settings, r.Clock);
        usage.Add("openai");
        usage.Add("gemini");
        usage.Add("local");
        Assert.Equal(3, usage.RequestsTotal());
        Assert.Equal(2, usage.RequestsTotal(["openai", "gemini", "custom"]));
    }

    [Fact]
    public void Whisper_tidy_repairs_AETHER_EVO_without_breaking_other_words()
    {
        Assert.Equal("AETHER EVO", AetherEvo.Voice.Whisper.Tidy("ether evo"));
        Assert.Equal("AETHER EVO", AetherEvo.Voice.Whisper.Tidy("ayther-evo"));
        Assert.Equal("AETHER EVO", AetherEvo.Voice.Whisper.Tidy("एथर ईवो"));
        Assert.Equal("hello Arvin", AetherEvo.Voice.Whisper.Tidy("hello Arvin"));
        Assert.Equal("either option works", AetherEvo.Voice.Whisper.Tidy("either option works"));
    }
}
