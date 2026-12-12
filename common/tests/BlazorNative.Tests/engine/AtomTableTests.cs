namespace BlazorNative.Tests;

public class AtomTableTests
{
    [Fact]
    public void KnownAtomsAreTheirConstants()
    {
        var atoms = new AtomTable();
        Assert.Equal(KnownAtoms.Count, KnownAtoms.Names.Length);
        Assert.Equal(KnownAtoms.Count + Css.CssKeywords.Names.Length, atoms.Count);      // no name given twice
        foreach (var field in typeof(KnownAtoms).GetFields().Where(f => f.IsLiteral && f.Name is not (nameof(KnownAtoms.FirstAttribute) or nameof(KnownAtoms.FirstParserName) or nameof(KnownAtoms.Count))))
        {
            int atom = (int)field.GetValue(null);
            Assert.Equal(field.Name, Pascal(atoms.Name(atom)));
        }
        Assert.Equal("id", atoms.Name(KnownAtoms.FirstAttribute));
        Assert.True(KnownAtoms.IsKnownElement(KnownAtoms.Figcaption) && !KnownAtoms.IsKnownElement(KnownAtoms.Id));
        foreach (var field in typeof(Css.CssKeywords).GetFields().Where(f => f.IsLiteral))
        {
            Assert.Equal(field.Name, Pascal(atoms.Name((int)field.GetValue(null)!)));
        }
    }

    /// <summary>A name as its constant is named: each hyphen-separated part capitalised (<c>annotation-xml</c>: AnnotationXml).</summary>
    private static string Pascal(string name)
        => string.Concat(name.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    [Fact]
    public void NamesInternOnceAndCaseMatters()
    {
        var atoms = new AtomTable(capacity: 4);
        int panel = atoms.Intern("panel");
        Assert.Equal(panel, atoms.Intern("panel".AsSpan()));
        Assert.Equal(panel, atoms.Find("panel"));
        Assert.NotEqual(panel, atoms.Intern("Panel"));
        Assert.Equal(AtomTable.None, atoms.Find("never-interned"));
        Assert.Equal(KnownAtoms.Div, atoms.Intern("div"));
    }

    [Fact]
    public void TheTableGrowsAndKeepsEveryName()
    {
        var atoms = new AtomTable(capacity: 16);
        var made = new int[20_000];
        for (int i = 0; i < made.Length; i++)
            made[i] = atoms.Intern("name-" + i);
        Assert.Equal(KnownAtoms.Count + Css.CssKeywords.Names.Length + made.Length, atoms.Count);
        for (int i = 0; i < made.Length; i++)
        {
            Assert.Equal(made[i], atoms.Find("name-" + i));
            Assert.Equal("name-" + i, atoms.Name(made[i]));
        }
    }
}
