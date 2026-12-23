namespace DocSearch.Tests;

/// <summary>Ranking settings from code (Engine.SetConfig, Options.Config) and from search.json, and their JSON form.</summary>
public sealed class ConfigTests
{
    static DocInput Doc(string id, string text)
    {
        var d = new DocInput { Id = id, Title = id };
        d.Chunks.Add((text, null));
        return d;
    }

    static List<string> Ids(RapuEngine e, string q) =>
        e.Read(ix => ix.Search(q, new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList());

    static RapuEngine Open(MemoryStorage mem, RapuEngine.Options? o = null)
    {
        var e = RapuEngine.Open(mem, o);
        e.Add([Doc("soda", "fizzy soda drink"), Doc("cola", "brown cola drink"), Doc("tea", "hot tea")]);
        return e;
    }

    [Fact]
    public void SetConfigAppliesNowAndSearchJsonIsNoLongerRead()
    {
        var mem = new MemoryStorage("cfg");
        using var e = Open(mem);
        Assert.Equal(["soda"], Ids(e, "soda"));
        Assert.False(e.ConfigFromCode);

        e.SetConfig(new SearchConfig { Synonyms = ["soda, cola"], Pins = [new PinRule("soda", "tea", 1)] });
        Assert.True(e.ConfigFromCode);
        var ids = Ids(e, "soda");
        Assert.Equal("tea", ids[0]);                      // pinned first
        Assert.Contains("cola", ids);                     // found through the synonym

        // A search.json written later is ignored: the settings came from code.
        mem.WriteText(SearchConfig.FileName, """{ "synonyms": { "rules": [] }, "pins": [] }""");
        e.CheckConfig(force: true);
        Assert.Equal("tea", Ids(e, "soda")[0]);
        Assert.Null(e.Current.Config.Source);
    }

    [Fact]
    public void OptionsConfigReplacesSearchJsonFromTheStart()
    {
        var mem = new MemoryStorage("cfg");
        mem.WriteText(SearchConfig.FileName, """{ "pins": [{ "query": "soda", "id": "tea", "position": 1 }] }""");
        using (var fromFile = RapuEngine.Open(mem))
            Assert.Single(fromFile.Current.Config.Pins);

        using var e = RapuEngine.Open(mem, new RapuEngine.Options { Config = new SearchConfig { TitleWeight = 4 } });
        Assert.True(e.ConfigFromCode);
        Assert.Empty(e.Current.Config.Pins);
        Assert.Equal(4, e.Current.Config.TitleWeight);
    }

    [Fact]
    public void JsonRoundTrips()
    {
        var c = new SearchConfig
        {
            TitleWeight = 3, BodyWeight = 0.5, Boosts = [new Boost("popularity", 0.6, BoostScale.Linear), new Boost("rating", 2)],
            Synonyms = ["soda, cola, pop", "car => automobile"], SynonymWeight = 0.8, TitleMatchWeight = 40,
            PhraseWeight = 2, PhraseDistance = 6, PhraseWindow = 50, CategoryFields = ["shelf", "section"],
            CategoryWeight = 500, CategorySeparator = " / ", Pins = [new PinRule("kettle", "sku-1042", 3)],
        };
        var back = SearchConfig.Parse(c.ToJson());
        Assert.Empty(back.Warnings);
        Assert.Equal(c.ToJson(), back.ToJson());
        Assert.Equal(c.Boosts, back.Boosts);
        Assert.Equal(["soda, cola, pop", "car => automobile"], back.Synonyms);
        Assert.Equal(new PinRule("kettle", "sku-1042", 3), back.Pins[0]);

        // The defaults survive a round trip too.
        Assert.Equal(new SearchConfig().ToJson(), SearchConfig.Parse(new SearchConfig().ToJson()).ToJson());
    }

    [Fact]
    public void BoostsAddUp()
    {
        // Settings change at run time: the cached results from before a change are not served after it.
        // One object, as older search.json files have it, is one boost.
        Assert.Equal([new Boost("views", 0.5)], SearchConfig.Parse("""{"boost": {"field": "views", "weight": 0.5}}""").Boosts);

        using var e = RapuEngine.Open(new MemoryStorage("boosts"));
        DocInput Doc(string id, double views, double rating) =>
            new DocInput { Id = id, Title = "Kettle " + id, Facets = { ["views"] = views, ["rating"] = rating } }.AddChunk("A kettle.");
        e.Add([Doc("a", 1000, 1), Doc("b", 10, 5), Doc("c", 300, 4)]);
        string Order() => e.Read(ix => string.Join("", ix.Search("kettle", new SearchOptions()).Hits.Select(h => h.Id)));
        e.SetConfig(new SearchConfig { Boosts = [new Boost("views", 1)] });
        Assert.Equal("acb", Order());
        e.SetConfig(new SearchConfig { Boosts = [new Boost("rating", 1, BoostScale.Linear)] });
        Assert.Equal("bca", Order());
        // ln(1001) + 1 = 7.9, ln(11) + 5 = 7.4, ln(301) + 4 = 9.7
        e.SetConfig(new SearchConfig { Boosts = [new Boost("views", 1), new Boost("rating", 1, BoostScale.Linear)] });
        Assert.Equal("cab", Order());

        Assert.Throws<ArgumentOutOfRangeException>(() => new Boost("views", -1));
        Assert.Contains(SearchConfig.Parse("""{"boost": [{"weight": 2}]}""").Warnings, w => w.Contains("no field"));
    }

    [Fact]
    public void BadValuesFailWhereTheyAreSet()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinRule("kettle", "sku-1", 0));
        Assert.Throws<ArgumentException>(() => new PinRule("kettle", "", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SearchConfig { PhraseDistance = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SearchConfig { TitleWeight = double.NaN });
        Assert.Throws<ArgumentException>(() => new SearchConfig { CategorySeparator = "" });

        // Rules that can't apply are warnings, as in search.json.
        var c = new SearchConfig { Synonyms = ["soda =>"], Pins = [new PinRule("!!", "x", 1)] };
        Assert.Equal(2, c.Warnings.Count);
    }
}
