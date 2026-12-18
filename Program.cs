using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

class Program
{
    static readonly HttpClient client = new HttpClient();

    [STAThread]
    static void Main()
    {
        MainAsync().GetAwaiter().GetResult();
    }

    static async Task MainAsync()
    {
        Console.WriteLine("=== FastSD CPU LoRA Scanner ===\n");
        Console.WriteLine("Kies in het pop-upvenster je 'lora_models' map...");

        string loraMap = KiesMap();

        if (string.IsNullOrEmpty(loraMap) || !Directory.Exists(loraMap))
        {
            Console.WriteLine("Geen geldige map gekozen. Programma wordt afgesloten.");
            Console.ReadKey();
            return;
        }

        Console.WriteLine($"Gekozen map: {loraMap}\n");

        string[] bestanden = Directory.GetFiles(loraMap, "*.safetensors");

        if (bestanden.Length == 0)
        {
            Console.WriteLine("Geen .safetensors bestanden gevonden in deze map!");
            Console.ReadKey();
            return;
        }

        Console.Write("Wil je bestanden automatisch een voorvoegsel geven (bijv. [SDXL]_naam.safetensors)? (j/n): ");
        bool autoHernoemen = (Console.ReadLine() ?? "").Trim().ToLower() == "j";
        Console.WriteLine();

        client.DefaultRequestHeaders.Add("User-Agent", "LoraScannerApp/1.0");

        StringBuilder rapport = new StringBuilder();
        rapport.AppendLine($"LORA OVERZICHT - Gegenereerd op {DateTime.Now:dd-MM-yyyy HH:mm}");
        rapport.AppendLine(new string('=', 70));

        foreach (string pad in bestanden)
        {
            string origineleNaam = Path.GetFileName(pad);
            Console.WriteLine(new string('-', 60));
            Console.WriteLine($"Scannen: {origineleNaam}");

            string gevondenBasisModel = "";
            string civitaiNaam = "Niet gevonden op Civitai";
            string triggerWordsTekst = "Geen";
            string civitaiLink = "-";

            try
            {
                // 1. Lokale metadata checken
                var meta = LeesMetadata(pad);
                if (meta != null && meta.TryGetValue("ss_base_model_version", out string? lokaalModel) && !string.IsNullOrEmpty(lokaalModel))
                {
                    gevondenBasisModel = lokaalModel;
                }

                // 2. Online check via Civitai API
                string hash = BerekenSha256(pad);
                var apiData = await ZoekOpCivitai(hash);

                if (apiData != null)
                {
                    civitaiNaam = apiData.Naam;
                    if (!string.IsNullOrEmpty(apiData.BasisModel))
                    {
                        gevondenBasisModel = apiData.BasisModel;
                    }
                    triggerWordsTekst = apiData.TriggerWords.Count > 0
                        ? string.Join(", ", apiData.TriggerWords)
                        : "Geen opgegeven";
                    civitaiLink = apiData.Link;
                }

                string prefix = BepaalPrefix(gevondenBasisModel);
                string uiteindelijkeNaam = origineleNaam;

                // Optioneel hernoemen
                if (autoHernoemen && !string.IsNullOrEmpty(prefix) && !origineleNaam.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    uiteindelijkeNaam = $"{prefix}_{origineleNaam}";
                    string nieuwPad = Path.Combine(loraMap, uiteindelijkeNaam);

                    if (!File.Exists(nieuwPad))
                    {
                        File.Move(pad, nieuwPad);
                        Console.WriteLine($"  [Hernoemd] -> {uiteindelijkeNaam}");
                    }
                }

                Console.WriteLine($"  Model:         {civitaiNaam}");
                Console.WriteLine($"  Basismodel:    {(string.IsNullOrEmpty(gevondenBasisModel) ? "Onbekend" : gevondenBasisModel)}");
                Console.WriteLine($"  Trigger words: {triggerWordsTekst}");

                rapport.AppendLine($"Bestand:       {uiteindelijkeNaam}");
                rapport.AppendLine($"Model naam:    {civitaiNaam}");
                rapport.AppendLine($"Basismodel:    {(string.IsNullOrEmpty(gevondenBasisModel) ? "Onbekend" : gevondenBasisModel)}");
                rapport.AppendLine($"Trigger words: {triggerWordsTekst}");
                rapport.AppendLine($"Civitai link:  {civitaiLink}");
                rapport.AppendLine(new string('-', 70));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [Fout] {ex.Message}");
                rapport.AppendLine($"Bestand: {origineleNaam} -> Fout bij verwerken: {ex.Message}");
                rapport.AppendLine(new string('-', 70));
            }

            await Task.Delay(500);
        }

        string rapportPad = Path.Combine(loraMap, "lora_overzicht.txt");
        await File.WriteAllTextAsync(rapportPad, rapport.ToString(), Encoding.UTF8);

        Console.WriteLine("\n" + new string('=', 60));
        Console.WriteLine($"Klaar! Overzicht opgeslagen in:\n{rapportPad}");
        Console.WriteLine("\nDruk op een toets om af te sluiten...");
        Console.ReadKey();
    }

    static string KiesMap()
    {
        using FolderBrowserDialog dialog = new FolderBrowserDialog();
        dialog.Description = "Selecteer je FastSD CPU 'lora_models' map";
        dialog.UseDescriptionForTitle = true;

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            return dialog.SelectedPath;
        }

        return AppDomain.CurrentDomain.BaseDirectory;
    }

    static string BepaalPrefix(string basisModel)
    {
        if (string.IsNullOrWhiteSpace(basisModel)) return "";
        string lower = basisModel.ToLower();

        if (lower.Contains("sd 1.5") || lower.Contains("sd15") || lower.Contains("v1-5")) return "[SD15]";
        if (lower.Contains("sdxl")) return "[SDXL]";
        if (lower.Contains("pony")) return "[Pony]";
        if (lower.Contains("flux")) return "[Flux]";
        if (lower.Contains("sd 2.")) return "[SD2]";

        string schoon = new string(basisModel.Where(c => char.IsLetterOrDigit(c)).ToArray());
        return string.IsNullOrEmpty(schoon) ? "" : $"[{schoon}]";
    }

    static string BerekenSha256(string bestandspad)
    {
        using FileStream fs = File.OpenRead(bestandspad);
        using SHA256 sha256 = SHA256.Create();
        return Convert.ToHexString(sha256.ComputeHash(fs));
    }

    static async Task<CivitaiInfo?> ZoekOpCivitai(string hash)
    {
        var uriBuilder = new UriBuilder
        {
            Scheme = "https",
            Host = "civitai.com",
            Path = "api/v1/model-versions/by-hash/" + hash
        };

        HttpResponseMessage response = await client.GetAsync(uriBuilder.Uri);

        if (!response.IsSuccessStatusCode) return null;

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        var info = new CivitaiInfo();

        if (root.TryGetProperty("model", out JsonElement modelEl) &&
            modelEl.TryGetProperty("name", out JsonElement nameEl))
        {
            info.Naam = nameEl.GetString() ?? "Onbekend";
        }

        if (root.TryGetProperty("modelId", out JsonElement idEl))
        {
            var linkBuilder = new UriBuilder
            {
                Scheme = "https",
                Host = "civitai.com",
                Path = "models/" + idEl.ToString()
            };
            info.Link = linkBuilder.Uri.ToString();
        }

        if (root.TryGetProperty("baseModel", out JsonElement baseEl))
        {
            info.BasisModel = baseEl.GetString() ?? "";
        }

        if (root.TryGetProperty("trainedWords", out JsonElement wordsEl) && wordsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement word in wordsEl.EnumerateArray())
            {
                string? w = word.GetString();
                if (!string.IsNullOrWhiteSpace(w)) info.TriggerWords.Add(w);
            }
        }

        return info;
    }


    static Dictionary<string, string>? LeesMetadata(string bestandspad)
    {
        using FileStream fs = new FileStream(bestandspad, FileMode.Open, FileAccess.Read);
        using BinaryReader reader = new BinaryReader(fs);

        ulong headerLengte = reader.ReadUInt64();
        byte[] headerBytes = reader.ReadBytes((int)headerLengte);
        string headerJson = Encoding.UTF8.GetString(headerBytes);

        using JsonDocument doc = JsonDocument.Parse(headerJson);
        if (doc.RootElement.TryGetProperty("__metadata__", out JsonElement metaElement))
        {
            var resultaat = new Dictionary<string, string>();
            foreach (JsonProperty prop in metaElement.EnumerateObject())
            {
                resultaat[prop.Name] = prop.Value.ToString();
            }
            return resultaat;
        }
        return null;
    }
}

class CivitaiInfo
{
    public string Naam { get; set; } = "Onbekend";
    public string BasisModel { get; set; } = "";
    public List<string> TriggerWords { get; set; } = new List<string>();
    public string Link { get; set; } = "-";
}
