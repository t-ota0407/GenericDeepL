using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GenericDeepL
{
    /// <summary>
    /// 翻訳先（<see cref="Settings.TargetLanguage"/>）の設定値。
    /// settings.json にこの文字列のまま保存されるため、値を変えると既存の設定が読めなくなる。
    /// </summary>
    public static class TargetLanguages
    {
        public const string Auto = "自動";
        public const string English = "英語";
        public const string Japanese = "日本語";
    }

    public class Settings
    {
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GenericDeepL");
        private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");
        private static readonly string SecureApiKeyFilePath = Path.Combine(SettingsDirectory, "api_key.dat");
        private static readonly JsonSerializerOptions SaveJsonOptions = new() { WriteIndented = true };

        /// <summary>確認なしで送信できる文字数の既定値。</summary>
        public const int DefaultConfirmThresholdLength = 20000;
        /// <summary>しきい値として設定可能な下限。</summary>
        public const int MinConfirmThresholdLength = 100;
        /// <summary>しきい値として設定可能な上限。</summary>
        public const int MaxConfirmThresholdLength = 200000;

        /// <summary>原文・翻訳結果の文字サイズの既定値（WPF の論理ピクセル）。</summary>
        public const int DefaultTextFontSize = 13;
        /// <summary>文字サイズとして受け付ける下限。</summary>
        public const int MinTextFontSize = 10;
        /// <summary>文字サイズとして受け付ける上限。</summary>
        public const int MaxTextFontSize = 32;

        /// <summary>
        /// APIキーはsettings.jsonに保存せず、DPAPIで暗号化したファイルに保存します。
        /// Debugビルドでは開発用に .env からの「読み込みのみ」行います（書き込みはしません）。
        /// </summary>
        [JsonIgnore]
        public string GoogleApiKey { get; set; } = string.Empty;
        public string ModelName { get; set; } = "";
        public string TargetLanguage { get; set; } = TargetLanguages.Auto;
        public bool RunAtStartup { get; set; } = true; // スタートアップ実行設定（標準で有効）

        /// <summary>
        /// この文字数を超えたら送信前に確認ダイアログを出す。
        /// クリップボードの内容は外部（Google）へ送信されるため、巨大なテキストを
        /// 意図せず送ってしまわないよう、しきい値を超えたときだけ確認をはさむ。
        /// </summary>
        public int ConfirmThresholdLength { get; set; } = DefaultConfirmThresholdLength;

        /// <summary>メイン画面の原文・翻訳結果の欄の文字サイズ。</summary>
        public int TextFontSize { get; set; } = DefaultTextFontSize;

        /// <summary>しきい値を設定可能な範囲に収める。</summary>
        public static int ClampConfirmThresholdLength(int value)
        {
            if (value < MinConfirmThresholdLength) return MinConfirmThresholdLength;
            if (value > MaxConfirmThresholdLength) return MaxConfirmThresholdLength;
            return value;
        }

        /// <summary>文字サイズを受け付ける範囲に収める。</summary>
        public static int ClampTextFontSize(int value) =>
            Math.Clamp(value, MinTextFontSize, MaxTextFontSize);

        public static Settings Load()
        {
            Settings? loaded = null;
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    var json = File.ReadAllText(SettingsFilePath);
                    loaded = JsonSerializer.Deserialize<Settings>(json);
                    if (loaded != null)
                    {
                        if (string.IsNullOrEmpty(loaded.ModelName))
                            loaded.ModelName = TranslationService.GetDefaultModel();
                        // 手編集などで範囲外の値が入っていても安全側に倒す
                        loaded.ConfirmThresholdLength = ClampConfirmThresholdLength(loaded.ConfirmThresholdLength);
                        loaded.TextFontSize = ClampTextFontSize(loaded.TextFontSize);
                    }
                }
            }
            catch (Exception)
            {
                // エラー時はデフォルト設定を返す
            }

            if (loaded == null)
            {
                loaded = new Settings
                {
                    ModelName = TranslationService.GetDefaultModel()
                };
            }

            // 常に DPAPI で暗号化した安全な保存場所から読み込む（Debug/Release 共通）
            var keyFromSecure = LoadApiKeyFromSecureStorage();
            if (!string.IsNullOrEmpty(keyFromSecure))
                loaded.GoogleApiKey = keyFromSecure;
#if DEBUG
            // Debug 時は .env も参照（開発用。secure が空なら .env の値を使う）
            if (string.IsNullOrEmpty(loaded.GoogleApiKey))
            {
                var keyFromEnv = LoadApiKeyFromEnv();
                if (!string.IsNullOrEmpty(keyFromEnv))
                    loaded.GoogleApiKey = keyFromEnv;
            }
#endif

            return loaded;
        }

        /// <summary>
        /// 設定と APIキーを保存する。
        /// </summary>
        /// <returns>
        /// 保存できたら true。失敗した場合はこのメソッド内でユーザーに通知済みで、false を返す
        /// （メモリ上の設定は変更済みのため、今回の起動中だけは変更が有効になる）。
        /// </returns>
        public bool Save()
        {
            try
            {
                // 既に存在する場合は何もしない
                Directory.CreateDirectory(SettingsDirectory);

                var json = JsonSerializer.Serialize(this, SaveJsonOptions);
                File.WriteAllText(SettingsFilePath, json);

                // APIキーは常に DPAPI で暗号化して保存する（Debug/Release 共通）。
                // Debug でも .env へは書き戻さない（平文がビルド出力に残るのを防ぐため）。
                SaveApiKeyToSecureStorage(GoogleApiKey);
                return true;
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    $"設定をファイルに保存できませんでした。変更は今回の起動中のみ有効です。\n\n{ex.Message}",
                    "設定の保存",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return false;
            }
        }

        /// <summary>
        /// Debugビルド専用。開発用に .env から APIキーを読み込む（読み取り専用。書き込みは行わない）。
        /// </summary>
        private static string? LoadApiKeyFromEnv()
        {
            var path = Path.Combine(AppContext.BaseDirectory, ".env");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadAllLines(path))
            {
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                var key = line.Substring(0, i).Trim();
                if (key.Equals("GOOGLE_API_KEY", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line.Substring(i + 1).Trim().Trim('"').Trim('\'');
                    return value;
                }
            }
            return null;
        }

        private static string? LoadApiKeyFromSecureStorage()
        {
            try
            {
                if (!File.Exists(SecureApiKeyFilePath)) return null;
                var encrypted = File.ReadAllBytes(SecureApiKeyFilePath);
                if (encrypted.Length == 0) return null;
                var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(decrypted);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// APIキーを DPAPI で暗号化して保存する。失敗時は例外を投げる（通知は <see cref="Save"/> が行う）。
        /// </summary>
        private static void SaveApiKeyToSecureStorage(string apiKey)
        {
            var plain = Encoding.UTF8.GetBytes(apiKey ?? string.Empty);
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(SecureApiKeyFilePath, encrypted);
        }
    }
}
