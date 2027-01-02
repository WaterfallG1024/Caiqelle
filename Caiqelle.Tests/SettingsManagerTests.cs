using System;
using System.IO;
using Caiqelle.Services;

namespace Caiqelle.Tests
{
    public class SettingsManagerTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly SettingsManager _settings;

        public SettingsManagerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"CaiqelleTests_{Guid.NewGuid():N}");
            _settings = new SettingsManager(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        [Fact]
        public void DefaultSettings_HaveExpectedValues()
        {
            Assert.True(_settings.IsIgnoreOutsideSelectionClick);
            Assert.False(_settings.IsRewindTileCompressionEnabled);
            Assert.False(_settings.IsAutoCopyToClipboard);
            Assert.False(_settings.IsAutoSaveAfterCopyEnabled);
            Assert.True(_settings.IsStickyTextStealthMode);
            Assert.True(_settings.IsStickyTextSaveEnabled);
            Assert.Equal(AccentTheme.Red, _settings.AccentTheme);
            Assert.True(_settings.IsActionUrlWhitelistEnabled);
        }

        [Fact]
        public void TryAddFolderMapping_ValidInput_Succeeds()
        {
            bool ok = _settings.TryAddFolderMapping("Screenshots", "s", createDirectory: false, out string err);

            Assert.True(ok);
            Assert.Equal(string.Empty, err);
            Assert.Contains(_settings.ImageFolderMappings, m => m.FolderName == "Screenshots" && m.Key == "S");
        }

        [Theory]
        [InlineData("", "A")]
        [InlineData("Test", "")]
        [InlineData("   ", "A")]
        public void TryAddFolderMapping_EmptyInput_Fails(string folder, string key)
        {
            bool ok = _settings.TryAddFolderMapping(folder, key, createDirectory: false, out string err);

            Assert.False(ok);
            Assert.NotEmpty(err);
        }

        [Theory]
        [InlineData("bad\\name")]
        [InlineData("bad/name")]
        [InlineData("bad:name")]
        [InlineData("bad*name")]
        [InlineData("bad?name")]
        public void TryAddFolderMapping_InvalidFolderChars_Fails(string folder)
        {
            bool ok = _settings.TryAddFolderMapping(folder, "A", createDirectory: false, out string err);

            Assert.False(ok);
            Assert.NotEmpty(err);
        }

        [Fact]
        public void TryAddFolderMapping_DuplicateFolderNameCaseInsensitive_Fails()
        {
            Assert.True(_settings.TryAddFolderMapping("Work", "W", createDirectory: false, out _));

            bool ok = _settings.TryAddFolderMapping("work", "X", createDirectory: false, out string err);

            Assert.False(ok);
            Assert.Contains("フォルダ名", err);
        }

        [Fact]
        public void TryAddFolderMapping_DuplicateKeyCaseInsensitive_Fails()
        {
            Assert.True(_settings.TryAddFolderMapping("Work", "W", createDirectory: false, out _));

            bool ok = _settings.TryAddFolderMapping("Other", "w", createDirectory: false, out string err);

            Assert.False(ok);
            Assert.Contains("キー", err);
        }

        [Fact]
        public void TryAddFolderMapping_DuplicateBothFolderAndKey_ReportsBoth()
        {
            Assert.True(_settings.TryAddFolderMapping("Work", "W", createDirectory: false, out _));

            bool ok = _settings.TryAddFolderMapping("work", "w", createDirectory: false, out string err);

            Assert.False(ok);
            Assert.Contains("フォルダ名", err);
            Assert.Contains("キー", err);
        }

        [Fact]
        public void TryUpdateFolderMapping_RenamesExistingFolderAndUpdatesKey()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTests_" + Guid.NewGuid().ToString("N"));
            string uniqueOld = "OldFolder_" + Guid.NewGuid().ToString("N")[..8];
            string uniqueNew = "NewFolder_" + Guid.NewGuid().ToString("N")[..8];
            string oldRealPath = SettingsManager.ResolveFolderPath(uniqueOld);
            string newRealPath = SettingsManager.ResolveFolderPath(uniqueNew);

            try
            {
                var mgr = new SettingsManager(tempDir);
                Assert.True(mgr.TryAddFolderMapping(uniqueOld, "Z", createDirectory: true, out _));
                Assert.True(Directory.Exists(oldRealPath));

                var target = Assert.Single(mgr.ImageFolderMappings, m => m.FolderName == uniqueOld);
                bool updated = mgr.TryUpdateFolderMapping(target, uniqueNew, "Y", out string err);

                Assert.True(updated, err);
                Assert.Equal(uniqueNew, target.FolderName);
                Assert.Equal("Y", target.Key);
                Assert.False(Directory.Exists(oldRealPath));
                Assert.True(Directory.Exists(newRealPath));
            }
            finally
            {
                try { if (Directory.Exists(oldRealPath)) Directory.Delete(oldRealPath, true); } catch { }
                try { if (Directory.Exists(newRealPath)) Directory.Delete(newRealPath, true); } catch { }
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void TryAddFolderMapping_Rejects45thMappingWhenAtMaxCount()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTests_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr = new SettingsManager(tempDir);
                const string allKeys = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/[]-^;:";
                int idx = 0;
                while (mgr.ImageFolderMappings.Count < SettingsManager.MaxFolderMappingCount && idx < allKeys.Length)
                {
                    string key = allKeys[idx++].ToString();
                    mgr.TryAddFolderMapping($"Folder_{idx}", key, createDirectory: false, out _);
                }

                Assert.Equal(SettingsManager.MaxFolderMappingCount, mgr.ImageFolderMappings.Count);
                bool added = mgr.TryAddFolderMapping("Folder_45", "@", createDirectory: false, out string err);

                Assert.False(added);
                Assert.Contains("44", err);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AutoSaveAfterCopySettings_PersistAcrossReload_AndNotifyAutoCopyChanged()
        {
            bool eventFired = false;
            _settings.AutoCopyChanged += () => eventFired = true;
            _settings.IsAutoCopyToClipboard = true;
            _settings.IsAutoSaveAfterCopyEnabled = true;
            _settings.AutoSaveRegionFolderName = "RegionDir";
            _settings.AutoSaveWindowFolderName = "WindowDir";
            _settings.AutoSaveFullscreenFolderName = "FullDir";
            _settings.SaveSettings();
            _settings.NotifyAutoCopyChanged();

            Assert.True(eventFired);

            var reloaded = new SettingsManager(_tempDir);
            Assert.True(reloaded.IsAutoCopyToClipboard);
            Assert.True(reloaded.IsAutoSaveAfterCopyEnabled);
            Assert.Equal("RegionDir", reloaded.AutoSaveRegionFolderName);
            Assert.Equal("WindowDir", reloaded.AutoSaveWindowFolderName);
            Assert.Equal("FullDir", reloaded.AutoSaveFullscreenFolderName);
        }

        [Fact]
        public void TryNormalizeAutoSaveFolderPath_ValidatesPathsSafely()
        {
            Assert.True(SettingsManager.TryNormalizeAutoSaveFolderPath(@"C:\Users\Test\Pictures\", out string norm));
            Assert.Equal(@"C:\Users\Test\Pictures", norm);

            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath("relative\\path", out _));
            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath(@"\\server\share\folder", out _));
            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath("//server/share/dir", out _));
            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath(@"\folder", out _));
            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath(@"C:\", out _));
            Assert.False(SettingsManager.TryNormalizeAutoSaveFolderPath("C:\\bad\0path", out _));
        }

        [Fact]
        public void LoadSettings_RecoversSafelyFromNullCollectionsAndOutOfRangeValues()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleCorrupt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string json = """
                {
                  "ImageFolderMappings": null,
                  "SavedStickyTexts": null,
                  "ActionUrlWhitelist": null,
                  "ActionMappings": null,
                  "JpegQuality": 999,
                  "RewindDurationSeconds": -10,
                  "RewindToggleShortcut": null,
                  "AutoCopyToggleShortcut": null
                }
                """;
                File.WriteAllText(Path.Combine(tempDir, "settings.json"), json);

                var mgr = new SettingsManager(tempDir);
                Assert.NotNull(mgr.ImageFolderMappings);
                Assert.NotEmpty(mgr.ImageFolderMappings);
                Assert.NotNull(mgr.SavedStickyTexts);
                Assert.NotNull(mgr.ActionUrlWhitelist);
                Assert.NotNull(mgr.ActionMappings);
                Assert.Equal(100, mgr.JpegQuality);
                Assert.Equal(3, mgr.RewindDurationSeconds);
                Assert.NotNull(mgr.RewindToggleShortcut);
                Assert.NotNull(mgr.AutoCopyToggleShortcut);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void IsSafeEntryName_RejectsMultiDotReservedDeviceNames()
        {
            Assert.False(SettingsManager.IsSafeEntryName("CON.a.png"));
            Assert.False(SettingsManager.IsSafeEntryName("nul.txt.bak"));
            Assert.False(SettingsManager.IsSafeEntryName("COM1.test.jpg"));
            Assert.True(SettingsManager.IsSafeEntryName("console_shots"));
        }

        [Fact]
        public void RewindCaptureIntervalSeconds_ClampsAndPersists()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleInterval_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                Assert.Equal(1, mgr.RewindCaptureIntervalSeconds);

                mgr.RewindCaptureIntervalSeconds = 0;
                Assert.Equal(1, mgr.RewindCaptureIntervalSeconds);

                mgr.RewindCaptureIntervalSeconds = 99;
                Assert.Equal(5, mgr.RewindCaptureIntervalSeconds);

                mgr.RewindCaptureIntervalSeconds = 3;
                mgr.SaveSettings();

                var reloaded = new SettingsManager(tempDir);
                Assert.Equal(3, reloaded.RewindCaptureIntervalSeconds);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void CalculateMaxFrameCount_ScalesWithInterval()
        {
            Assert.Equal(60, RewindService.CalculateMaxFrameCount(60, 1));
            Assert.Equal(30, RewindService.CalculateMaxFrameCount(60, 2));
            Assert.Equal(20, RewindService.CalculateMaxFrameCount(60, 3));
            Assert.Equal(15, RewindService.CalculateMaxFrameCount(60, 4));
            Assert.Equal(12, RewindService.CalculateMaxFrameCount(60, 5));
            // 境界値・クランプ確認
            Assert.Equal(60, RewindService.CalculateMaxFrameCount(60, 0));
            Assert.Equal(12, RewindService.CalculateMaxFrameCount(60, 10));
            Assert.Equal(1, RewindService.CalculateMaxFrameCount(1, 5));
        }

        [Fact]
        public void CalculateScaledMaxDuration_RespectsIntervalAndCap()
        {
            Assert.Equal(60, Caiqelle.ViewModels.MainViewModel.CalculateScaledMaxDuration(60, 1));
            Assert.Equal(120, Caiqelle.ViewModels.MainViewModel.CalculateScaledMaxDuration(60, 2));
            Assert.Equal(300, Caiqelle.ViewModels.MainViewModel.CalculateScaledMaxDuration(60, 5));
            Assert.Equal(1200, Caiqelle.ViewModels.MainViewModel.CalculateScaledMaxDuration(600, 5));
        }

        [Fact]
        public void AccentThemes_IncludesFiveNewColorsAndPersists()
        {
            Assert.Equal(12, ThemeService.AvailableThemes.Count);
            Assert.Equal(12, ThemeService.AvailableThemes.Select(t => t.Theme).Distinct().Count());

            var removedThemes = new[]
            {
                AccentTheme.Emerald,
                AccentTheme.Gold,
                AccentTheme.Lime,
                AccentTheme.White
            };
            foreach (var removed in removedThemes)
            {
                Assert.DoesNotContain(ThemeService.AvailableThemes, t => t.Theme == removed);
                Assert.Equal(AccentTheme.Red, ThemeService.NormalizeTheme(removed));
            }

            var newThemes = new[]
            {
                AccentTheme.Indigo,
                AccentTheme.Teal,
                AccentTheme.Sakura,
                AccentTheme.Coral,
                AccentTheme.Slate
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTheme_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                foreach (var theme in newThemes)
                {
                    Assert.Contains(ThemeService.AvailableThemes, t => t.Theme == theme);

                    var mgr = new SettingsManager(tempDir);
                    mgr.AccentTheme = theme;
                    mgr.SaveSettings();

                    var reloaded = new SettingsManager(tempDir);
                    Assert.Equal(theme, reloaded.AccentTheme);
                }

                // 廃止テーマが保存されていた場合は既定の Red へフォールバックする
                foreach (var removed in removedThemes)
                {
                    var mgr = new SettingsManager(tempDir);
                    mgr.AccentTheme = removed;
                    mgr.SaveSettings();

                    var reloaded = new SettingsManager(tempDir);
                    Assert.Equal(AccentTheme.Red, reloaded.AccentTheme);
                }
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void SettingsManager_CorruptJson_DoesNotOverwriteAndRecoversFromBackup()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleCorrupt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 初回保存 → 2回目保存で .bak を作成
                var mgr = new SettingsManager(tempDir);
                mgr.AccentTheme = AccentTheme.Blue;
                mgr.SaveSettings();
                mgr.AccentTheme = AccentTheme.Teal;
                mgr.SaveSettings();

                string settingsPath = Path.Combine(tempDir, "settings.json");
                Assert.True(File.Exists(settingsPath + ".bak"));

                // 主ファイルを破損させても .bak から復旧すること
                File.WriteAllText(settingsPath, "{corrupt");
                var recovered = new SettingsManager(tempDir);
                Assert.Equal(AccentTheme.Blue, recovered.AccentTheme);

                // .bak も破損させた場合は既存ファイルを初期値で上書きしないこと
                File.WriteAllText(settingsPath + ".bak", "\0\0\0");
                var failed = new SettingsManager(tempDir);
                Assert.Equal("{corrupt", File.ReadAllText(settingsPath));
                failed.AccentTheme = AccentTheme.Indigo;
                failed.SaveSettings();
                Assert.Equal("{corrupt", File.ReadAllText(settingsPath));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AutoExportTranscriptFolderPath_RejectsUncPath()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleUnc_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                mgr.AutoExportTranscriptFolderPath = @"\\attacker.example.com\share";
                Assert.Equal(string.Empty, mgr.AutoExportTranscriptFolderPath);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void DpapiHelper_MaskValue_HandlesSurrogatePairSafely()
        {
            string masked = DpapiHelper.MaskValue("𠮷田太郎");
            Assert.StartsWith("𠮷", masked);
            Assert.Equal("𠮷•••", masked);
        }

        [Fact]
        public void ActionPromptSnippet_EncryptsWithDpapiAndPersistsAcrossReload()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqellePrompt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                bool added = mgr.TryAddActionPromptSnippet(
                    "/review",
                    "コードレビュー",
                    "機密プロンプト本文_SECRET_123",
                    "",
                    out string err);
                Assert.True(added, err);

                // 同じトリガー・対象範囲の重複は拒否されること
                Assert.False(mgr.TryAddActionPromptSnippet("/review", "重複", "本文", "", out _));

                // settings.json に平文本文がそのまま保存されていないこと（DPAPI 暗号化）
                string rawJson = File.ReadAllText(Path.Combine(tempDir, "settings.json"));
                Assert.DoesNotContain("機密プロンプト本文_SECRET_123", rawJson);
                Assert.Contains("dpapi2:", rawJson);

                // リロード後に復号して一致すること
                var reloaded = new SettingsManager(tempDir);
                var snapshot = reloaded.GetActionPromptSnippetsSnapshot();
                Assert.Single(snapshot);
                Assert.Equal("/review", snapshot[0].Trigger);
                Assert.Equal("コードレビュー", snapshot[0].Title);
                Assert.Equal("機密プロンプト本文_SECRET_123", snapshot[0].PlainPrompt);

                // 更新・削除
                Assert.True(reloaded.TryUpdateActionPromptSnippet(snapshot[0].Id, "/rev", "更新後", "新しい本文", "github.com", out _));
                Assert.Equal("/rev", reloaded.GetActionPromptSnippetsSnapshot()[0].Trigger);
                Assert.True(reloaded.RemoveActionPromptSnippet(snapshot[0].Id));
                Assert.Empty(reloaded.GetActionPromptSnippetsSnapshot());
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void ActionRefreshSettings_PersistAcrossReload()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleActionRefresh_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                Assert.True(mgr.IsActionUiaHybridEnabled);
                Assert.True(mgr.IsActionPromptExpandEnabled);
                Assert.True(mgr.IsActionErrorAssistEnabled);
                Assert.Equal(ActionErrorSearchEngine.Google, mgr.ActionErrorSearchEngine);

                mgr.IsActionUiaHybridEnabled = false;
                mgr.IsActionPromptExpandEnabled = false;
                mgr.IsActionErrorAssistEnabled = false;
                mgr.ActionErrorSearchEngine = ActionErrorSearchEngine.DuckDuckGo;
                mgr.SaveSettings();

                var reloaded = new SettingsManager(tempDir);
                Assert.False(reloaded.IsActionUiaHybridEnabled);
                Assert.False(reloaded.IsActionPromptExpandEnabled);
                Assert.False(reloaded.IsActionErrorAssistEnabled);
                Assert.Equal(ActionErrorSearchEngine.DuckDuckGo, reloaded.ActionErrorSearchEngine);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void TranslationSettings_PersistAndSanitizeInvalidEnumValues()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTransSettings_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.Auto, mgr.TranslationSourceLanguage);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.Japanese, mgr.TranslationTargetLanguage);
                Assert.True(mgr.IsTranslationAutoDetectSourceEnabled);
                Assert.True(mgr.IsTranslationPreserveLineBreaksEnabled);

                mgr.TranslationSourceLanguage = Caiqelle.Services.Translation.TranslationLanguage.English;
                mgr.TranslationTargetLanguage = Caiqelle.Services.Translation.TranslationLanguage.Korean;
                mgr.IsTranslationAutoDetectSourceEnabled = false;
                mgr.IsTranslationPreserveLineBreaksEnabled = false;
                mgr.SaveSettings();

                var reloaded = new SettingsManager(tempDir);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.English, reloaded.TranslationSourceLanguage);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.Korean, reloaded.TranslationTargetLanguage);
                Assert.False(reloaded.IsTranslationAutoDetectSourceEnabled);
                Assert.False(reloaded.IsTranslationPreserveLineBreaksEnabled);

                // 不正な Enum 値や Target=Auto が保存されていた場合は安全にフォールバックすること
                File.WriteAllText(Path.Combine(tempDir, "settings.json"), """
                {
                  "TranslationSourceLanguage": 999,
                  "TranslationTargetLanguage": 0
                }
                """);
                var sanitized = new SettingsManager(tempDir);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.Auto, sanitized.TranslationSourceLanguage);
                Assert.Equal(Caiqelle.Services.Translation.TranslationLanguage.Japanese, sanitized.TranslationTargetLanguage);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void UiDesignStyle_PersistsAndSanitizesInvalidEnumValues()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleUiDesign_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mgr = new SettingsManager(tempDir);
                Assert.Equal(UiDesignStyle.Default, mgr.UiDesignStyle);

                mgr.UiDesignStyle = UiDesignStyle.Frost;
                mgr.SaveSettings();

                var reloaded = new SettingsManager(tempDir);
                Assert.Equal(UiDesignStyle.Frost, reloaded.UiDesignStyle);

                File.WriteAllText(Path.Combine(tempDir, "settings.json"), """
                {
                  "UiDesignStyle": 99
                }
                """);
                var sanitized = new SettingsManager(tempDir);
                Assert.Equal(UiDesignStyle.Default, sanitized.UiDesignStyle);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
