using System.Diagnostics;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// Every pipeline's fragment shader within a size budget, measured as a driver sees it: its specialization constants
/// folded (Performance-Plan.md P23), so that a feature cannot grow a shader past what small GPUs run (Tech-Debt S124).
/// </summary>
/// <remarks>
/// Needs <c>spirv-opt</c> (SPIRV-Tools) on the path, as the build needs <c>glslc</c>. A newer SPIRV-Tools may fold a few
/// instructions differently: a budget a new version alone breaks is re-measured, not raised blindly.
/// </remarks>
public sealed class ShaderSizeTests(ITestOutputHelper output)
{
    /// <summary>The most instructions each variant may have, by <see cref="UiRenderer.PipelineVariants"/>' names.</summary>
    private static readonly Dictionary<string, int> Budgets = new()
    {
        ["Quad, kinds Fills, tests None"] = 256,
        ["Quad, kinds Fills, tests RoundedClips"] = 506,
        ["Quad, kinds Fills, tests Transforms"] = 329,
        ["Quad, kinds Fills, tests RoundedClips, Transforms"] = 558,
        ["Quad, kinds Gradients, tests None"] = 417,
        ["Quad, kinds Gradients, tests RoundedClips"] = 667,
        ["Quad, kinds Gradients, tests Transforms"] = 488,
        ["Quad, kinds Gradients, tests RoundedClips, Transforms"] = 717,
        ["Quad, kinds Borders, tests None"] = 956,
        ["Quad, kinds Borders, tests RoundedClips"] = 1205,
        ["Quad, kinds Borders, tests Transforms"] = 1023,
        ["Quad, kinds Borders, tests RoundedClips, Transforms"] = 1251,
        ["Quad, kinds Gradients, Borders, tests None"] = 1105,
        ["Quad, kinds Gradients, Borders, tests RoundedClips"] = 1354,
        ["Quad, kinds Gradients, Borders, tests Transforms"] = 1172,
        ["Quad, kinds Gradients, Borders, tests RoundedClips, Transforms"] = 1400,
        ["Quad, kinds Shadows, tests None"] = 676,
        ["Quad, kinds Shadows, tests RoundedClips"] = 925,
        ["Quad, kinds Shadows, tests Transforms"] = 748,
        ["Quad, kinds Shadows, tests RoundedClips, Transforms"] = 976,
        ["Quad, kinds Gradients, Shadows, tests None"] = 829,
        ["Quad, kinds Gradients, Shadows, tests RoundedClips"] = 1078,
        ["Quad, kinds Gradients, Shadows, tests Transforms"] = 901,
        ["Quad, kinds Gradients, Shadows, tests RoundedClips, Transforms"] = 1129,
        ["Quad, kinds Borders, Shadows, tests None"] = 1353,
        ["Quad, kinds Borders, Shadows, tests RoundedClips"] = 1601,
        ["Quad, kinds Borders, Shadows, tests Transforms"] = 1421,
        ["Quad, kinds Borders, Shadows, tests RoundedClips, Transforms"] = 1648,
        ["Quad, kinds All, tests None"] = 1502,
        ["Quad, kinds All, tests RoundedClips"] = 1750,
        ["Quad, kinds All, tests Transforms"] = 1570,
        ["Quad, kinds All, tests RoundedClips, Transforms"] = 1797,
        ["Glyph, tests None"] = 148,
        ["Glyph, tests RoundedClips"] = 408,
        ["Glyph, tests Transforms"] = 321,
        ["Glyph, tests RoundedClips, Transforms"] = 553,
        ["Image, tests None"] = 316,                                 // a mask's tint 15 (Web-Pages-Plan WE10)
        ["Image, tests RoundedClips"] = 573,
        ["Image, tests Transforms"] = 396,
        ["Image, tests RoundedClips, Transforms"] = 631,
    };

    [Fact]
    public void EveryPipelineVariantIsWithinItsBudget()
    {
        (string Name, SpirvSize Size)[] sizes = UiRenderer.PipelineVariants().Select(v => (v.Name, SpirvSize.Folded(v.Fragment, v.Constant))).ToArray();
        foreach ((string name, SpirvSize size) in sizes)
            output.WriteLine($"{name}: {size}");
        Assert.Equal(Budgets.Keys.Order(), sizes.Select(s => s.Name).Order());
        Assert.Empty(sizes.Where(s => s.Size.Instructions > Budgets[s.Name]).Select(s => $"{s.Name}: {s.Size.Instructions} over {Budgets[s.Name]}"));
    }

    [Fact]
    public void FoldingRemovesWhatTheConstantTurnsOff()
    {
        (string Name, uint[] Fragment, uint Constant) glyph = UiRenderer.PipelineVariants().First(v => v.Name == "Glyph, tests None");
        Assert.True(SpirvSize.Folded(glyph.Fragment, glyph.Constant).Instructions < SpirvSize.Folded(glyph.Fragment, 3).Instructions);
    }
}

/// <summary>A SPIR-V module's size: instructions in all, blocks (<c>OpLabel</c>), divisions (<c>OpFDiv</c>), and <c>length()</c> calls.</summary>
internal readonly record struct SpirvSize(int Instructions, int Blocks, int Divisions, int Lengths)
{
    private const ushort OpExtInst = 12, OpFDiv = 136, OpLabel = 248, GlslLength = 66;

    /// <summary>
    /// The size of <paramref name="module"/> once spirv-opt has set its specialization constant 0 to
    /// <paramref name="constant"/>, frozen it, folded what follows from it, and optimised (<c>-O</c>), as a driver
    /// specializing the pipeline would.
    /// </summary>
    public static SpirvSize Folded(uint[] module, uint constant)
    {
        var start = new ProcessStartInfo("spirv-opt", ["--set-spec-const-default-value", $"0:{constant}", "--freeze-spec-const", "--fold-spec-const-op-composite", "-O", "-", "-o", "-"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process process = Process.Start(start)!;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        var folded = new MemoryStream();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(folded);
        process.StandardInput.BaseStream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(module.AsSpan()));
        process.StandardInput.Close();
        copy.Wait();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"spirv-opt failed: {errors.Result}");
        return Of(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(folded.ToArray()));
    }

    /// <summary>Counts <paramref name="module"/>'s instructions past its five-word header.</summary>
    public static SpirvSize Of(ReadOnlySpan<uint> module)
    {
        int instructions = 0, blocks = 0, divisions = 0, lengths = 0;
        for (int i = 5; i < module.Length;)
        {
            uint word = module[i];
            int count = (int)(word >> 16);
            Assert.True(count > 0, "a SPIR-V instruction of no words");
            ushort opcode = (ushort)word;
            instructions++;
            blocks += opcode == OpLabel ? 1 : 0;
            divisions += opcode == OpFDiv ? 1 : 0;
            lengths += opcode == OpExtInst && module[i + 4] == GlslLength ? 1 : 0;
            i += count;
        }
        return new SpirvSize(instructions, blocks, divisions, lengths);
    }

    public override string ToString() => $"{Instructions} instructions, {Blocks} blocks, {Divisions} divisions, {Lengths} length()";
}
