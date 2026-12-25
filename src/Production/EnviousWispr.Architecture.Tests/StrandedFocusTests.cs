using System.Xml.Linq;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// When the control that had focus leaves the screen, the window drops focus on the sidebar's resize handle, the last
/// tab stop. A keyboard user then sees a box beside the sidebar and a screen reader is sent there (#571).
/// </summary>
public sealed class StrandedFocusTests
{
    [Fact]
    public void TheResizeHandleHandsBackFocusThatWasOnlyDroppedOnIt()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var app = Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App");
        var handle = XDocument.Load(Path.Combine(app, "MainWindow.xaml")).Descendants()
            .Single(element => element.Name.LocalName == "SidebarResizeHandle");

        Assert.Equal("SidebarResizeHandle_GettingFocus", (string?)handle.Attribute("GettingFocus"));
        Assert.Contains(
            "private void SidebarResizeHandle_GettingFocus(",
            File.ReadAllText(Path.Combine(app, "MainWindow.SetupLeaveGuards.cs")),
            StringComparison.Ordinal);
    }
}
