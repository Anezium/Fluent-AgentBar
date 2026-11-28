using Xunit;

namespace FluentAgentBar.Tests;

public sealed class DetailSectionFoldingTests
{
    private static readonly Windows.UI.Color Accent = Windows.UI.Color.FromArgb(255, 1, 2, 3);

    private static QuotaWindowUsage Window(string label) => new(label, 50, true, null, Accent);

    [Fact]
    public void RowsOnlyGroupsBecomeSectionsOfTheBarsGroup()
    {
        List<QuotaGroupUsage> folded = UsageService.FoldDetailSections(
        [
            new QuotaGroupUsage(string.Empty, [Window("Included API")]),
            new QuotaGroupUsage("Allowances", []) { Rows = [new QuotaDetailRow("Included API", "€25.50 / €25.50")] },
            new QuotaGroupUsage("This month", []) { Rows = [new QuotaDetailRow("API spend", "€50.02")] }
        ]);

        QuotaGroupUsage group = Assert.Single(folded);
        Assert.Equal(["Allowances", "This month"], group.Sections.Select(section => section.Title));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, group.SectionsVisibility);

        group.DetailsExpanded = true;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, group.SectionsVisibility);
    }

    [Fact]
    public void RowsStayVisibleWhenThereIsNothingElseToShow()
    {
        List<QuotaGroupUsage> groups =
        [
            new QuotaGroupUsage("Account", []) { Rows = [new QuotaDetailRow("Credits", "12")] }
        ];

        List<QuotaGroupUsage> folded = UsageService.FoldDetailSections(groups);

        QuotaGroupUsage group = Assert.Single(folded);
        Assert.Empty(group.Sections);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, group.RowsVisibility);
    }

    [Fact]
    public void ExpandingTheProviderExpandsItsSections()
    {
        QuotaGroupUsage group = new(string.Empty, [Window("Weekly")])
        {
            Sections = [new QuotaDetailSection("This month", [new QuotaDetailRow("Spend", "$1")])]
        };
        ProfileUsage profile = new("Main", string.Empty, string.Empty, 50, 50, true, Accent) { QuotaGroups = [group] };
        ProviderUsage provider = new("Mistral", "M", [profile]);

        Assert.True(provider.HasExpandableContent);
        provider.IsHistoryExpanded = true;
        Assert.True(group.DetailsExpanded);
        provider.IsHistoryExpanded = false;
        Assert.False(group.DetailsExpanded);
    }
}
