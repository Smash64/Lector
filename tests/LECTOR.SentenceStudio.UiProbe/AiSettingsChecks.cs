using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;
using Lector.Infrastructure.ModelServices;

internal static partial class Probe
{
    private static async Task VerifyAiSettings()
    {
        var directory = Directory.CreateTempSubdirectory("LECTOR-provider-settings-");
        try
        {
            var assembly = typeof(Lector.App.App).Assembly;
            var storeType = assembly.GetType("Lector.App.SettingsStore", throwOnError: true)!;
            var store = Activator.CreateInstance(storeType, directory.FullName)!;
            var read = storeType.GetMethod("Read")!;
            var windowType = assembly.GetType("Lector.App.SettingsWindow", throwOnError: true)!;
            using var chatGpt = new ChatGptAiProvider(directory.FullName);
            var geminiKeys = new AiKeyStore(directory.FullName, GeminiCliAiProvider.CredentialFileName, "LECTOR_PROBE_GEMINI_KEY");
            var deepSeekKeys = new AiKeyStore(directory.FullName, DeepSeekAiProvider.CredentialFileName, "LECTOR_PROBE_DEEPSEEK_KEY");
            var remote = new TestCatalog();
            using var deepSeek = (DeepSeekAiProvider)Activator.CreateInstance(typeof(DeepSeekAiProvider), Hidden, null,
                [deepSeekKeys, new HttpClient(remote)], null)!;

            Window Open()
            {
                var window = (Window)Activator.CreateInstance(windowType,
                    [directory.FullName, store, read.Invoke(store, null), Array.Empty<OcrLanguage>(), null,
                        chatGpt, deepSeek, geminiKeys, (Func<Task>)(() => Task.CompletedTask), null, null])!;
                window.Show();
                return window;
            }

            var settings = Open();
            try
            {
                await Pump();
                var refresh = ByLabel<Button>(settings, "刷新模型");
                Require(refresh.IsEnabled, "Model refresh should allow retry.");
                Click(refresh);
                await Pump();
                Require(refresh.IsEnabled && Descendants<TextBlock>(settings).Any(t => t.IsVisible &&
                    t.Text == (string)settings.FindResource("Settings.ModelsReconnect")), "Missing reconnect guidance.");
                var swatches = Descendants<System.Windows.Controls.Primitives.UniformGrid>(settings)
                    .Single(grid => grid.Children.OfType<Button>().Any(button => Equals(button.Tag, "mist")));
                Require(swatches.Columns == 6 && swatches.Children.Count == 12 &&
                    swatches.Children.OfType<Button>().All(button => button.Height == 40 && button.ActualWidth > 0),
                    "Verso themes should fit in two rows of six.");
                var choices = swatches.Children.OfType<Button>().ToArray();
                Require(string.Join(" ", choices.Select(b => b.Content)) == "淡紫 墨绿 灰调 旧韵 草木 浅粉 天青 日光 暖黄 冰灰 黑白 落霞",
                    "Verso palette names or order changed.");
                Click(choices[8]);
                var mode = ByLabel<ComboBox>(settings, "主题");
                mode.SelectedValue = "dark";
                await Pump();
                Require(Equals(settings.Background, settings.FindResource("Page")) &&
                    Equals(settings.Foreground, settings.FindResource("Ink")) &&
                    Equals(mode.Foreground, settings.FindResource("Ink")), "Settings did not follow dark mode.");
                swatches.BringIntoView();
                await Pump();
                SaveThemePreview(settings, "settings-dark");
                mode.SelectedValue = "light";
                await Pump();
                Require(choices[8].BorderThickness.Left == 2 && settings.Background.ToString() == "#FFFFF3C4",
                    "Night mode changed the remembered daytime palette.");
                mode.SelectedValue = "dark";
                Click(choices[0]);
                await Pump();
                Require((string)mode.SelectedValue == "light" && settings.Background.ToString() == "#FFF6F3FC",
                    "Choosing mist did not exit the night reader.");
                SaveThemePreview(settings, "settings-light");
                var picker = ByLabel<ComboBox>(settings, "默认 AI 服务");
                Require(picker.Items.Count == 4 && (string)picker.SelectedValue == "ChatGpt",
                    "An existing ChatGPT setup did not default to ChatGPT.");
                picker.SelectedValue = "AntigravityCli";
                await Pump();
                ByLabel<TextBox>(settings, "CLI 可执行文件路径").Text = @"C:\Tools\agy.exe";
                ByLabel<TextBox>(settings, "默认模型（可留空）").Text = "agy-model-fixture";
                ByLabel<ComboBox>(settings, "回复速度与推理深度").SelectedValue = "high";

                picker.SelectedValue = "GeminiCli";
                await Pump();
                ByLabel<TextBox>(settings, "默认模型（可留空）").Text = "gemini-fixture";
                ByLabel<PasswordBox>(settings, "API Key").Password = "gemini-test-fixture";

                picker.SelectedValue = "DeepSeek";
                await Pump();
                ByLabel<PasswordBox>(settings, "API Key").Password = "deepseek-test-fixture";
                var test = Descendants<Button>(settings).Single(button => button.IsVisible && Equals(button.Content, "测试连接"));
                Click(test);
                await Until(() => remote.Requests == 1 && test.IsEnabled, "DeepSeek model discovery did not complete.");
                var model = ByLabel<ComboBox>(settings, "默认模型");
                model.SelectedValue = "deepseek-v4-pro";
                ByLabel<ComboBox>(settings, "回复速度与推理深度").SelectedValue = "max";
            }
            finally { settings.Close(); }
            Require(geminiKeys.HasSavedKey && deepSeekKeys.HasSavedKey, "Closing did not store both credentials.");
            var saved = File.ReadAllText(Path.Combine(directory.FullName, "settings.json"));
            Require(!saved.Contains("-test-fixture", StringComparison.Ordinal), "A key was written in plain text to settings.");
            using var document = JsonDocument.Parse(saved);
            var json = document.RootElement;
            Require(json.GetProperty("AntigravityPath").GetString() == @"C:\Tools\agy.exe" &&
                json.GetProperty("AntigravityModel").GetString() == "agy-model-fixture" &&
                json.GetProperty("AntigravityEffort").GetString() == "high" &&
                json.GetProperty("GeminiModel").GetString() == "gemini-fixture" &&
                json.GetProperty("DeepSeekModel").GetString() == "deepseek-v4-pro" &&
                json.GetProperty("DeepSeekEffort").GetString() == "max",
                "Switching services did not preserve the settings for each one.");

            settings = Open();
            try
            {
                await Pump();
                var picker = ByLabel<ComboBox>(settings, "默认 AI 服务");
                Require((string)picker.SelectedValue == "DeepSeek", "Reopening Settings changed the preferred provider.");
                Require(ByLabel<PasswordBox>(settings, "API Key").Password.Length == 0,
                    "Saved credentials should never be filled into the password box.");
            }
            finally { settings.Close(); }
            Console.WriteLine("AI settings WPF: four providers, independent model/effort selection, DeepSeek catalog and protected save on close passed.");
        }
        finally { directory.Delete(recursive: true); }

        static T ByLabel<T>(DependencyObject root, string label) where T : FrameworkElement =>
            Descendants<T>(root).Single(control => control.IsVisible && AutomationProperties.GetName(control) == label);

        static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
        {
            if (root is T match) yield return match;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i)))
                    yield return child;
        }
    }

    private sealed class TestCatalog : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri?.AbsolutePath == "/models" && request.Headers.Authorization?.Parameter == "deepseek-test-fixture",
                "The connection test did not use the newly entered credential.");
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"deepseek-v4-pro","name":"Pro","effort":{"supported_levels":["high","max"]}}]}""")
            });
        }
    }
}
