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
