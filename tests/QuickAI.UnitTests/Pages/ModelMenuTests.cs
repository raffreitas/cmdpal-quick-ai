using System.Linq;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Commands;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Pages;

[TestClass]
public sealed class ModelMenuTests
{
    private static readonly string[] ModelNames = ["Fast model", "Deep model"];

    [TestMethod]
    public async Task MenuListsEveryModelAndMarksTheSelectedOne()
    {
        using var fixture = await PageFixture.CreateAsync(TwoModels());

        var menu = ModelMenu.Build(fixture.Catalog)!;

        var options = Options(menu);
        Assert.AreEqual("Fast model", menu.Subtitle);
        CollectionAssert.AreEqual(ModelNames, options.Select(option => option.Command.Name).ToArray());
        Assert.AreEqual(Glyphs.CheckMark, options[0].Command.Icon?.Dark?.Icon);
        Assert.AreNotEqual(Glyphs.CheckMark, options[1].Command.Icon?.Dark?.Icon);
    }

    [TestMethod]
    public async Task ChoosingAModelAppliesItToTheNextQuestionWithoutGenerating()
    {
        var provider = TwoModels();
        using var fixture = await PageFixture.CreateAsync(provider);
        var options = Options(ModelMenu.Build(fixture.Catalog)!);

        ((IInvokableCommand)options[1].Command).Invoke(null);

        Assert.AreEqual("deep", fixture.Catalog.Snapshot.Selected!.Id);
        Assert.AreEqual("deep", fixture.Catalog.Prepare("next")!.Model.Id);
        Assert.AreEqual(0, provider.GenerationCalls);
    }

    [TestMethod]
    public async Task MenuIsOmittedWithoutModels()
    {
        using var fixture = await PageFixture.CreateAsync();
        await fixture.Auth.Service.SignOutAsync(fixture.Auth.AccountId);

        Assert.IsNull(ModelMenu.Build(fixture.Catalog));
    }

    private static FakeAiProvider TwoModels() => new() { Models = [new("fast", "Fast model"), new("deep", "Deep model")] };

    private static ICommandContextItem[] Options(CommandContextItem menu) => menu.MoreCommands!.Cast<ICommandContextItem>().ToArray();
}
