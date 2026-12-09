using Avalonia.Controls;
using Lector.Core.SentenceStudio;
using static Lector.App.Localizer;

namespace Lector.App;

internal sealed class StudioWindow : Window
{
    private readonly StudioWorkspace studio;

    internal StudioWindow(Workspace workspace, string? input)
    {
        Title = Text("Studio.Open");
        Width = 1070;
        Height = 745;
        MinWidth = 680;
        MinHeight = 405;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        studio = new StudioWorkspace(workspace, input);
        studio.CloseRequested += Close;
        studio.StructureFullScreenChanged += enabled => WindowState = enabled ? WindowState.FullScreen : WindowState.Normal;
        Content = studio;
        Closed += (_, _) => studio.Discard();
    }

    internal void ShowAnalysis(SentenceAnalysis analysis) => studio.ShowAnalysis(analysis);
}
