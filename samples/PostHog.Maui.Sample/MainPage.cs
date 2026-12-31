namespace PostHog.Maui.Sample;

public sealed class MainPage : ContentPage
{
    public MainPage()
    {
        var client = IPlatformApplication.Current!.Services.GetRequiredService<IPostHogMauiClient>();
        var status = new Label();

        var card = new Entry { Placeholder = "Card number (masked by MaskResolver)", AutomationId = "card", Text = "4242 4242 4242 4242" };
        var password = new Entry { Placeholder = "Password (always masked)", IsPassword = true, Text = "hunter2" };
        var name = new Entry { Placeholder = "Name (not masked)", Text = "Jane Doe" };
        var save = new Button { Text = "Save", AutomationId = "save" };
        save.Clicked += (_, _) => client.Capture("form_saved");
        var login = new Button { Text = "Identify", AutomationId = "identify" };
        login.Clicked += (_, _) => client.Identify("sample-user", new Dictionary<string, object> { ["role"] = "admin" });
        var logout = new Button { Text = "Reset", AutomationId = "reset" };
        logout.Clicked += (_, _) => client.Reset();
        // Dialogs and popups open in their own layer or window; replay captures and masks them too.
        var prompt = new Button { Text = "Prompt", AutomationId = "prompt" };
        prompt.Clicked += async (_, _) => status.Text = await DisplayPromptAsync("Rename", "New name", initialValue: "Jane Doe") ?? status.Text;
        var alert = new Button { Text = "Alert", AutomationId = "alert" };
        alert.Clicked += async (_, _) => await DisplayAlertAsync("Saved", "Your changes were saved.", "OK");
        var plan = new Picker { Title = "Plan", AutomationId = "plan", ItemsSource = new[] { "Free", "Pro", "Team" } };

        // The web view gets the desktop's ids so posthog-js could bootstrap into the same session.
        var web = new WebView
        {
            HeightRequest = 220,
            Source = new HtmlWebViewSource
            {
                Html = $"""
                    <html><body style="background:#1d4aff;color:white;font:24px sans-serif">
                    <h1>WebView2 content</h1>
                    <p>distinct id: {client.DistinctId}<br>session id: {client.SessionId}</p>
                    </body></html>
                    """,
            },
        };

        var form = new VerticalStackLayout { Spacing = 12, Padding = 24, Children = { card, password, name, new HorizontalStackLayout { Spacing = 8, Children = { save, login, logout, prompt, alert } }, plan, status, web } };
        PostHogScreen.SetName(form, "ProfileForm");
        Content = new ScrollView { Content = form };

        Dispatcher.StartTimer(TimeSpan.FromSeconds(1), () =>
        {
            status.Text = $"Replay active: {client.IsSessionReplayActive}  Session: {client.SessionId}";
            return true;
        });
    }
}
