using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Networking;
using UnityEngine.UI;
using TMPro;

namespace AutoChallengeSwap
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.tanner.bloobs.autochallengeswap";
        public const string PluginName = "Auto Challenge Swap";
        public const string PluginVersion = "2.19.3";

        internal static ManualLogSource Log;

        // --- Core toggles ---
        internal static ConfigEntry<bool> ModEnabled;
        internal static ConfigEntry<KeyCode> ToggleKey;
        internal static ConfigEntry<KeyCode> LockKey;
        internal static ConfigEntry<bool> VerboseLogging;
        internal static ConfigEntry<bool> CheckForUpdates;
        internal static ConfigEntry<bool> PreferNearestCompletion;
        internal static ConfigEntry<string> LowPriorityTypesRaw;
        internal static ConfigEntry<string> LockedIdsRaw;
        internal static ConfigEntry<bool> PinTotalXP;
        internal static ConfigEntry<bool> AutoRepeatables;
        internal static ConfigEntry<bool> EvictManualChallenges;
        internal static ConfigEntry<bool> FillEmptyWithAmbient;
        internal static ConfigEntry<bool> AutoTrackSoulBindingSell;
        internal static ConfigEntry<bool> AutoTrackSoulBindingBank;
        internal static ConfigEntry<string> BackgroundFillRaw;
        internal static ConfigEntry<bool> SuppressNotifications;
        internal static ConfigEntry<bool> RespectAutoProgress;
        internal static ConfigEntry<int> AmbientIdleSeconds;
        internal static ConfigEntry<bool> ConcurrentBury;
        internal static ConfigEntry<float> UpdateIntervalSeconds;
        internal static ConfigEntry<float> RollingWindowSeconds;
        internal static ConfigEntry<float> DropUntracked;
        internal static ConfigEntry<bool> ShowFloatingETA;
        internal static ConfigEntry<float> FloatingETAX;
        internal static ConfigEntry<float> FloatingETAY;
        internal static ConfigEntry<int> FloatingETACount;
        internal static ConfigEntry<int> DashboardTextSize;
        // --- Combat ---
        internal static ConfigEntry<bool> KillSwapAtDeath;
        internal static ConfigEntry<bool> DropTotalXpInCombat;

        // --- Rule lists (advanced) ---
        internal static ConfigEntry<string> ActionTypesRaw;
        internal static ConfigEntry<string> CombatTypesRaw;
        internal static ConfigEntry<string> ExcludedSkillsRaw;
        internal static ConfigEntry<string> ExcludedTypesRaw;

        // --- One checkbox per skill, added at runtime once game data is loaded ---
        internal static readonly Dictionary<string, ConfigEntry<bool>> SkillAutoTrack =
            new Dictionary<string, ConfigEntry<bool>>(StringComparer.OrdinalIgnoreCase);
        private bool _skillsBound;

        // --- cached challenge data (populated once the game is ready) ---
        internal static ChallengeData[] AllChallenges;
        internal static Dictionary<string, ChallengeData> ById =
            new Dictionary<string, ChallengeData>(StringComparer.Ordinal);

        private const string SkillsSection = "8 - Auto-Track Skills (uncheck to exclude)";

        private T MigratedValue<T>(string section, string key, T defaultValue, string legacySection, string legacyKey)
        {
            if (Config.TryGetEntry(new ConfigDefinition(section, key), out ConfigEntry<T> current))
                return current.Value;
            if (Config.TryGetEntry(new ConfigDefinition(legacySection, legacyKey), out ConfigEntry<T> legacy))
                return legacy.Value;
            return defaultValue;
        }

        private void Awake()
        {
            Log = Logger;

            ModEnabled = Config.Bind("1 - General", "Enabled", true,
                "Master toggle. When off, the mod never touches your challenge slots (manage them manually).");
            ToggleKey = Config.Bind("1 - General", "ToggleKey", KeyCode.F8,
                "Hotkey to flip Enabled on/off in-game.");
            LockKey = Config.Bind("1 - General", "LockKey", KeyCode.F9,
                "Hotkey to lock/unlock the challenges currently in your slots. Locked challenges are never changed by the mod and survive restarts; the mod auto-manages only the remaining slots.");
            VerboseLogging = Config.Bind("1 - General", "VerboseLogging", false,
                "Write detailed decisions to the BepInEx log (useful while tuning).");
            CheckForUpdates = Config.Bind("1 - General", "CheckForUpdates", true,
                "On startup, check GitHub for a newer release and show an in-game notice if one exists. No files are downloaded or changed.");

            AutoRepeatables = Config.Bind("2 - Activity Tracking", "AutoRepeatables", MigratedValue("2 - Activity Tracking", "AutoRepeatables", true, "2 - Behavior", "AutoRepeatables"),
                "After a challenge is fully completed, keep auto-tracking its repeatable version.");
            EvictManualChallenges = Config.Bind("2 - Activity Tracking", "EvictManualChallenges", MigratedValue("2 - Activity Tracking", "EvictManualChallenges", false, "2 - Behavior", "EvictManualChallenges"),
                "If false, challenges you tracked by hand are never auto-removed. If true, any slot may be swapped.");
            AutoTrackSoulBindingSell = Config.Bind("3 - Secondary Activities", "AutoTrackSoulBindingSell", MigratedValue("3 - Secondary Activities", "AutoTrackSoulBindingSell", true, "2 - Behavior", "AutoTrackSoulBindingSell"),
                "Auto-track the SoulBinding Auto Sell Gold challenge while selling gold. This active activity is separate from passive SoulBinding XP tracking.");
            AutoTrackSoulBindingBank = Config.Bind("3 - Secondary Activities", "AutoTrackSoulBindingBank", MigratedValue("3 - Secondary Activities", "AutoTrackSoulBindingBank", true, "2 - Behavior", "AutoTrackSoulBindingBank"),
                "Auto-track the SoulBinding Auto Bank challenge while banking items. This active activity is separate from passive SoulBinding XP tracking.");
            ConcurrentBury = Config.Bind("3 - Secondary Activities", "ConcurrentBury", MigratedValue("3 - Secondary Activities", "ConcurrentBury", true, "2 - Behavior", "ConcurrentBury"),
                "Track 'Bury' alongside your main action so it shares slots instead of evicting the primary activity.");
            FillEmptyWithAmbient = Config.Bind("4 - Passive Fills", "FillEmptyWithAmbient", MigratedValue("4 - Passive Fills", "FillEmptyWithAmbient", true, "2 - Behavior", "FillEmptyWithAmbient"),
                "Let non-excluded passive challenges (e.g. Travel Distance) fill EMPTY leftover slots. They never evict anything.");
            PinTotalXP = Config.Bind("4 - Passive Fills", "PinTotalXP", MigratedValue("4 - Passive Fills", "PinTotalXP", true, "2 - Behavior", "PinTotalXP"),
                "Keep 'Gain Total Experience XP' permanently in a slot so it never gets swapped out.");
            BackgroundFillRaw = Config.Bind("4 - Passive Fills", "BackgroundFillSkills", MigratedValue("4 - Passive Fills", "BackgroundFillSkills", "SoulBinding", "2 - Behavior", "BackgroundFillSkills"),
                "Comma-separated skills whose XP challenges fill any leftover slot during ANY activity (even while actively skilling), not just when idle. For passive/background skills like SoulBinding that progress on their own. These bypass the idle timer and the per-skill exclusion below. They still only fill genuinely empty slots and never evict anything. Leave blank to disable.");
            PreferNearestCompletion = Config.Bind("2 - Activity Tracking", "PreferNearestCompletion", MigratedValue("2 - Activity Tracking", "PreferNearestCompletion", true, "2 - Behavior", "PreferNearestCompletion"),
                "When challenges compete for limited slots (esp. combat), prefer the ones closest to finishing their current tier so you clear challenges (and unlock slots) faster.");
            RespectAutoProgress = Config.Bind("2 - Activity Tracking", "RespectAutoProgress", MigratedValue("2 - Activity Tracking", "RespectAutoProgress", true, "2 - Behavior", "RespectAutoProgress"),
                "Integrity: only auto-track a challenge up to the tier depth your purchased 'Auto Progress' upgrade covers. Tier 1 is always allowed; deeper tiers require the matching Auto Progress level (so the mod doesn't hand out unlimited progression for free).");
            AmbientIdleSeconds = Config.Bind("4 - Passive Fills", "AmbientIdleSeconds", MigratedValue("4 - Passive Fills", "AmbientIdleSeconds", 10, "2 - Behavior", "AmbientIdleSeconds"),
                new ConfigDescription("Passive challenges wait this many real-time seconds after active work before filling empty slots.", new AcceptableValueRange<int>(0, 120)));
            SuppressNotifications = Config.Bind("1 - General", "SuppressNotifications", MigratedValue("1 - General", "SuppressNotifications", true, "2 - Behavior", "SuppressNotifications"),
                "Hide the 'Challenge Started / Abandoned' popups generated by automatic swaps.");
            UpdateIntervalSeconds = Config.Bind("2 - Activity Tracking", "UpdateIntervalSeconds", MigratedValue("2 - Activity Tracking", "UpdateIntervalSeconds", 2.0f, "2 - Behavior", "UpdateIntervalSeconds"),
                new ConfigDescription("Real-time seconds between slot evaluations. Higher values reduce tracker flicker.", new AcceptableValueRange<float>(0.1f, 10.0f)));
            RollingWindowSeconds = Config.Bind("2 - Activity Tracking", "RollingWindowSeconds", MigratedValue("2 - Activity Tracking", "RollingWindowSeconds", 15.0f, "2 - Behavior", "RollingWindowSeconds"),
                new ConfigDescription("Real-time seconds of history used to calculate completion ETA.", new AcceptableValueRange<float>(1.0f, 60.0f)));
            DropUntracked = Config.Bind("2 - Activity Tracking", "DropUntracked", MigratedValue("2 - Activity Tracking", "DropUntracked", 60.0f, "2 - Behavior", "DropUntracked"),
                new ConfigDescription("Real-time seconds without progress before a mod-managed challenge is dropped. Set to 0 to disable.", new AcceptableValueRange<float>(0.0f, 600.0f)));

            KillSwapAtDeath = Config.Bind("5 - Combat", "KillSwapAtDeath", MigratedValue("5 - Combat", "KillSwapAtDeath", true, "3 - Combat", "KillSwapAtDeath"),
                "At the instant an enemy dies, briefly track its 'Kill X' challenge so the kill counts, then revert. Lets you farm Hits/Damage AND Kills on limited slots.");
            DropTotalXpInCombat = Config.Bind("5 - Combat", "DropTotalXpInCombat", MigratedValue("5 - Combat", "DropTotalXpInCombat", false, "3 - Combat", "DropTotalXpInCombat"),
                "While in combat, don't pin Total XP — frees that slot for Hit/Damage/Kill. (Total XP still applies to your other activities.)");

            ShowFloatingETA = Config.Bind("6 - Dashboard", "ShowFloatingETA", MigratedValue("6 - Dashboard", "ShowFloatingETA", true, "5 - Dashboard", "ShowFloatingETA"),
                "Show a custom, draggable UI panel tracking your recent challenge ETAs.");

            FloatingETACount = Config.Bind("6 - Dashboard", "DashboardSize", MigratedValue("6 - Dashboard", "DashboardSize", 6, "5 - Dashboard", "DashboardSize"),
                new ConfigDescription("How many of your most recently active challenges to display in the dashboard.", new AcceptableValueRange<int>(1, 8)));

            DashboardTextSize = Config.Bind("6 - Dashboard", "DashboardTextSize", MigratedValue("6 - Dashboard", "DashboardTextSize", 15, "5 - Dashboard", "DashboardTextSize"),
                new ConfigDescription("Font size of the text in the dashboard.", new AcceptableValueRange<int>(10, 30)));
            FloatingETAX = Config.Bind("6 - Dashboard", "PositionX", MigratedValue("6 - Dashboard", "PositionX", 20f, "5 - Dashboard", "PositionX"), "Dashboard X position (updates automatically when you drag it).");
            FloatingETAY = Config.Bind("6 - Dashboard", "PositionY", MigratedValue("6 - Dashboard", "PositionY", -200f, "5 - Dashboard", "PositionY"), "Dashboard Y position (updates automatically when you drag it).");

            ActionTypesRaw = Config.Bind("7 - Advanced Rules", "ActionTypes",
                MigratedValue("7 - Advanced Rules", "ActionTypes", "Mine,Chop,Fish,Forage,Gather,Grow,Steal,Cook,Craft,Burn,Sacrifice", "4 - Rules (advanced)", "ActionTypes"),
                new ConfigDescription("Comma-separated ChallengeType names that count as intentional 'actions' and drive a slot recompute.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            if (!Split(ActionTypesRaw.Value).Any(s => string.Equals(s, nameof(ChallengeType.Sacrifice), StringComparison.OrdinalIgnoreCase)))
                ActionTypesRaw.Value = string.IsNullOrWhiteSpace(ActionTypesRaw.Value)
                    ? nameof(ChallengeType.Sacrifice)
                    : ActionTypesRaw.Value.TrimEnd() + ",Sacrifice";
            CombatTypesRaw = Config.Bind("7 - Advanced Rules", "CombatTypes", MigratedValue("7 - Advanced Rules", "CombatTypes", "Hit,Damage,ReduceDamage", "4 - Rules (advanced)", "CombatTypes"),
                new ConfigDescription("Comma-separated ChallengeType names treated as ongoing combat (tracked while fighting). ReduceDamage = block/mitigation.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            ExcludedSkillsRaw = Config.Bind("7 - Advanced Rules", "ExtraExcludedSkills", MigratedValue("7 - Advanced Rules", "ExtraExcludedSkills", "", "4 - Rules (advanced)", "ExtraExcludedSkills"),
                new ConfigDescription("Extra comma-separated skill names to exclude, on top of the per-skill checkboxes below.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            ExcludedTypesRaw = Config.Bind("7 - Advanced Rules", "ExcludedTypes", MigratedValue("7 - Advanced Rules", "ExcludedTypes", "", "4 - Rules (advanced)", "ExcludedTypes"),
                new ConfigDescription("Comma-separated ChallengeType names that are NEVER auto-tracked (e.g. 'Distance').", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            LowPriorityTypesRaw = Config.Bind("7 - Advanced Rules", "LowPriorityTypes", MigratedValue("7 - Advanced Rules", "LowPriorityTypes", "Heal,ReduceDamage", "4 - Rules (advanced)", "LowPriorityTypes"),
                new ConfigDescription("Comma-separated ChallengeType names ranked BELOW everything else when slots are contested (the slow 'trickle' challenges).", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            LockedIdsRaw = Config.Bind("7 - Advanced Rules", "LockedChallengeIds", MigratedValue("7 - Advanced Rules", "LockedChallengeIds", "", "4 - Rules (advanced)", "LockedChallengeIds"),
                new ConfigDescription("Internal: challenge IDs you've locked with the Lock hotkey. Usually managed via the hotkey, not edited by hand.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));

            RebuildCaches();
            // Rebuild parsed caches AND force the next event to re-evaluate slots. Without the
            // recompute, toggling a behavior setting (e.g. RespectAutoProgress) mid-activity does
            // nothing until you switch activities, because HandleAction short-circuits on an
            // unchanged action key. Mirrors what the F8 toggle does.
            Config.SettingChanged += (_, __) => { RebuildCaches(); Patches.ForceRecomputeNext(); };

            new Harmony(PluginGuid).PatchAll(typeof(Patches));
            Log.LogInfo($"{PluginName} v{PluginVersion} loaded. Enabled={ModEnabled.Value}, ToggleKey={ToggleKey.Value}");

            if (CheckForUpdates.Value)
                StartCoroutine(UpdateChecker.Check(PluginName, PluginVersion));
        }

        private void Update()
        {
            if (!_skillsBound) TryBindGameData();

            Patches.DropStaleTracked();

            if (Input.GetKeyDown(ToggleKey.Value))
            {
                ModEnabled.Value = !ModEnabled.Value;
                Patches.ForceRecomputeNext();
                Log.LogInfo($"Auto Challenge Swap {(ModEnabled.Value ? "ENABLED" : "DISABLED")}");
                var mgr = ChallengeManager.Instance;
                if (mgr != null)
                {
                    string color = ModEnabled.Value ? "#66FF66" : "#FF6666";
                    string state = ModEnabled.Value ? "ON" : "OFF";
                    mgr.ShowMessage($"Auto Challenge Swap: <color={color}>{state}</color>");
                }
            }

            if (Input.GetKeyDown(LockKey.Value))
                Patches.ToggleLockCurrent();
        }

        // Discover the game's challenge list once ChallengeManager exists: cache it, build an
        // id lookup, and add one exclusion checkbox per skill.
        private void TryBindGameData()
        {
            var mgr = ChallengeManager.Instance;
            if (mgr == null) return;

            var field = AccessTools.Field(typeof(ChallengeManager), "allChallengesData");
            var all = field?.GetValue(mgr) as ChallengeData[];
            if (all == null || all.Length == 0) return; // not ready yet — retry next frame

            AllChallenges = all;
            ById = new Dictionary<string, ChallengeData>(StringComparer.Ordinal);
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in all)
            {
                if (c == null) continue;
                if (!string.IsNullOrEmpty(c.challengeId)) ById[c.challengeId] = c;
                if (!string.IsNullOrEmpty(c.skill)) names.Add(c.skill);
                if (c.type == ChallengeType.Experience && !string.IsNullOrEmpty(c.targetItemName))
                    names.Add(c.targetItemName);
            }

            foreach (var name in names)
            {
                bool defaultAllow = !string.Equals(name, "SoulBinding", StringComparison.OrdinalIgnoreCase);
                SkillAutoTrack[name] = Config.Bind(SkillsSection, name, defaultAllow,
                    $"When checked, '{name}' challenges may be auto-tracked. Uncheck to exclude them.");
            }

            _skillsBound = true;
            Log.LogInfo($"Bound game data: {all.Length} challenges, {SkillAutoTrack.Count} skill toggles.");

            // Spawn the custom draggable ETA overlay
            ETADashboardUI.Create();
        }

        // --- parsed rule caches ---
        internal static HashSet<ChallengeType> ActionTypes = new HashSet<ChallengeType>();
        internal static HashSet<ChallengeType> CombatTypes = new HashSet<ChallengeType>();
        internal static HashSet<ChallengeType> ExcludedTypes = new HashSet<ChallengeType>();
        internal static HashSet<ChallengeType> LowPriorityTypes = new HashSet<ChallengeType>();
        internal static HashSet<string> ExtraExcludedSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static HashSet<string> BackgroundFillSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static HashSet<string> Locked = new HashSet<string>(StringComparer.Ordinal);

        private static bool _persisting;

        private static void RebuildCaches()
        {
            ActionTypes = ParseTypes(ActionTypesRaw.Value);
            // These are active SoulBinding-tree activities, not passive SoulBinding XP.
            // Add them after parsing so existing configs also receive the support.
            if (AutoTrackSoulBindingSell.Value) ActionTypes.Add(ChallengeType.AutoSellGold);
            if (AutoTrackSoulBindingBank.Value) ActionTypes.Add(ChallengeType.AutoBank);
            CombatTypes = ParseTypes(CombatTypesRaw.Value);
            ExcludedTypes = ParseTypes(ExcludedTypesRaw.Value);
            LowPriorityTypes = ParseTypes(LowPriorityTypesRaw.Value);
            ExtraExcludedSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in Split(ExcludedSkillsRaw.Value))
                ExtraExcludedSkills.Add(s);
            BackgroundFillSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in Split(BackgroundFillRaw.Value))
                BackgroundFillSkills.Add(s);
            if (!_persisting)
            {
                Locked = new HashSet<string>(Split(LockedIdsRaw.Value), StringComparer.Ordinal);
            }
        }

        internal static void PersistLocked()
        {
            _persisting = true;
            LockedIdsRaw.Value = string.Join(",", Locked);
            _persisting = false;
        }

        private static HashSet<ChallengeType> ParseTypes(string raw)
        {
            var set = new HashSet<ChallengeType>();
            foreach (string s in Split(raw))
            {
                if (Enum.TryParse<ChallengeType>(s, true, out var t)) set.Add(t);
                else if (Log != null) Log.LogWarning($"Unknown ChallengeType in config: '{s}'");
            }
            return set;
        }

        private static IEnumerable<string> Split(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) yield break;
            foreach (string part in raw.Split(','))
            {
                string p = part.Trim();
                if (p.Length > 0) yield return p;
            }
        }

        internal static bool IsNameExcluded(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (SkillAutoTrack.TryGetValue(name, out var entry) && !entry.Value) return true;
            if (ExtraExcludedSkills.Contains(name)) return true;
            return false;
        }
    }

    // Lightweight "is there a newer release?" check against the GitHub Releases API.
    // Notify-only: it never downloads or changes any file. If the latest release tag is a
    // higher version than this build, it logs it and shows one in-game notice.
    internal static class UpdateChecker
    {
        // ---- Set GitHubOwner to your GitHub account once the repo exists. While it's empty
        //      the check is skipped entirely (no network call), so builds stay inert until set.
        private const string GitHubOwner = "Gorillix";
        private const string GitHubRepo = "AutoChallengeSwap";

        public static IEnumerator Check(string pluginName, string currentVersion)
        {
            if (string.IsNullOrEmpty(GitHubOwner)) yield break;

            string url = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";
            using (var req = UnityWebRequest.Get(url))
            {
                req.SetRequestHeader("User-Agent", "BloobsMod-UpdateCheck"); // GitHub rejects requests without one
                req.SetRequestHeader("Accept", "application/vnd.github+json");
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log.LogInfo($"Update check skipped ({req.error}).");
                    yield break;
                }

                // Only need the release tag; pull it out directly rather than pulling in a JSON lib.
                var m = Regex.Match(req.downloadHandler.text, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
                if (!m.Success) yield break;

                string latest = m.Groups[1].Value.TrimStart('v', 'V');
                if (!(Version.TryParse(latest, out var newV) && Version.TryParse(currentVersion, out var curV) && newV > curV))
                    yield break;

                string releasesUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases/latest";
                Plugin.Log.LogWarning($"{pluginName}: update available — v{latest} (you have v{currentVersion}). {releasesUrl}");

                // Wait until the game UI / EventSystem exists, then show a persistent clickable notice.
                float t = 0f;
                while (ChallengeManager.Instance == null && t < 90f) { t += Time.unscaledDeltaTime; yield return null; }
                UpdateNotice.Show(
                    $"<b>{pluginName}</b> update available: <color=#FFE066>v{latest}</color>\n" +
                    "<size=80%><color=#9FB3C8>Left-click to open GitHub  ·  right-click or ✕ to dismiss</color></size>",
                    releasesUrl);
            }
        }
    }

    // A persistent, clickable "update available" panel. Unlike the game's transient toast it
    // stays on screen until the user dismisses it: left-click opens the GitHub releases page,
    // right-click or the ✕ button closes it. It builds its own top-most overlay canvas so it
    // doesn't depend on any game UI.
    internal class UpdateNotice : MonoBehaviour, IPointerClickHandler
    {
        private const string RootName = "BloobsModUpdateNotice";
        private string _url;

        // Count notices already on screen. Every Bloobs mod names its notice root the same, so
        // this also sees notices from a sibling mod and lets the new one stack below instead of
        // overlapping it.
        private static int CountExisting()
        {
            int n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                if (c != null && c.gameObject != null && c.gameObject.name == RootName) n++;
            return n;
        }

        public static void Show(string message, string url)
        {
            try
            {
                // Clicks need an EventSystem; the game has one, but create a fallback just in case.
                if (EventSystem.current == null)
                {
                    var es = new GameObject("BloobsModEventSystem",
                        typeof(EventSystem), typeof(StandaloneInputModule));
                    DontDestroyOnLoad(es);
                }

                int slot = CountExisting();
                var go = new GameObject(RootName);
                DontDestroyOnLoad(go);

                var canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000; // above game UI
                var scaler = go.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                go.AddComponent<GraphicRaycaster>();

                var notice = go.AddComponent<UpdateNotice>();
                notice._url = url;
                notice.Build(message, slot);
            }
            catch (Exception ex) { Plugin.Log.LogError("UpdateNotice failed: " + ex); }
        }

        private void Build(string message, int slot)
        {
            TMP_FontAsset font = ResolveFont();

            // Panel, pinned to the top-right corner. This is the click surface; because this
            // component (IPointerClickHandler) sits on the parent canvas, clicks on the panel
            // bubble up to OnPointerClick, while the ✕ button (its own handler) does not.
            var panel = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panel.transform.SetParent(transform, false);
            var prt = panel.GetComponent<RectTransform>();
            prt.anchorMin = prt.anchorMax = prt.pivot = new Vector2(1f, 1f);
            prt.anchoredPosition = new Vector2(-24f, -24f - slot * 108f);
            prt.sizeDelta = new Vector2(390f, 96f);
            panel.GetComponent<Image>().color = new Color(0.07f, 0.09f, 0.13f, 0.97f);

            // Accent bar down the left edge.
            var accent = new GameObject("Accent", typeof(RectTransform), typeof(Image));
            accent.transform.SetParent(panel.transform, false);
            var art = accent.GetComponent<RectTransform>();
            art.anchorMin = new Vector2(0f, 0f); art.anchorMax = new Vector2(0f, 1f);
            art.pivot = new Vector2(0f, 0.5f);
            art.sizeDelta = new Vector2(5f, 0f); art.anchoredPosition = Vector2.zero;
            var ai = accent.GetComponent<Image>();
            ai.color = new Color(0.40f, 0.80f, 1f, 1f);
            ai.raycastTarget = false;

            // Message text.
            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(panel.transform, false);
            var trt = textGo.GetComponent<RectTransform>();
            trt.anchorMin = new Vector2(0f, 0f); trt.anchorMax = new Vector2(1f, 1f);
            trt.offsetMin = new Vector2(16f, 8f); trt.offsetMax = new Vector2(-30f, -8f);
            var txt = textGo.AddComponent<TextMeshProUGUI>();
            if (font != null) txt.font = font;
            txt.fontSize = 18f;
            txt.color = Color.white;
            txt.alignment = TextAlignmentOptions.Left;
            txt.richText = true;
            txt.raycastTarget = false; // let the panel receive the click
            txt.text = message;

            // Close (✕) button, top-right. Its own click handler dismisses without opening the URL.
            var closeGo = new GameObject("Close", typeof(RectTransform), typeof(Image), typeof(Button));
            closeGo.transform.SetParent(panel.transform, false);
            var crt = closeGo.GetComponent<RectTransform>();
            crt.anchorMin = crt.anchorMax = crt.pivot = new Vector2(1f, 1f);
            crt.anchoredPosition = new Vector2(-5f, -5f);
            crt.sizeDelta = new Vector2(22f, 22f);
            closeGo.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.08f);
            closeGo.GetComponent<Button>().onClick.AddListener(Dismiss);

            var xGo = new GameObject("X", typeof(RectTransform));
            xGo.transform.SetParent(closeGo.transform, false);
            var xrt = xGo.GetComponent<RectTransform>();
            xrt.anchorMin = Vector2.zero; xrt.anchorMax = Vector2.one;
            xrt.offsetMin = Vector2.zero; xrt.offsetMax = Vector2.zero;
            var xtxt = xGo.AddComponent<TextMeshProUGUI>();
            if (font != null) xtxt.font = font;
            xtxt.text = "✕";
            xtxt.fontSize = 15f;
            xtxt.color = new Color(1f, 1f, 1f, 0.85f);
            xtxt.alignment = TextAlignmentOptions.Center;
            xtxt.raycastTarget = false;
        }

        private static TMP_FontAsset ResolveFont()
        {
            var f = TMP_Settings.defaultFontAsset;
            if (f != null) return f;
            foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
                if (t != null && t.font != null) return t.font;
            return null;
        }

        public void OnPointerClick(PointerEventData e)
        {
            if (e.button == PointerEventData.InputButton.Right) { Dismiss(); return; }
            if (e.button == PointerEventData.InputButton.Left && !string.IsNullOrEmpty(_url))
                Application.OpenURL(_url);
        }

        private void Dismiss()
        {
            if (this != null && gameObject != null) Destroy(gameObject);
        }
    }

    internal static class Patches
    {
        // The action target currently reflected in the slots, e.g. "Mine:Mithril".
        private static string _currentActionKey;

        // IDs the mod itself placed. Anything NOT here is a manual pick, protected unless
        // EvictManualChallenges is on.
        private static readonly HashSet<string> _modManaged = new HashSet<string>();

        // Combat recency: challengeId -> unscaled time last seen. Used to know which combat
        // challenges are "active" right now (adapts to your selected style automatically).
        private static readonly Dictionary<string, float> _combatSeen = new Dictionary<string, float>();
        private static readonly Dictionary<string, float> _secondarySeen = new Dictionary<string, float>();
        private static readonly HashSet<string> _primaryManagedIds = new HashSet<string>();
        private static string _combatSignature;
        private const float CombatWindow = 20f;
        private const float SecondaryWindow = 20f;
        private const float CombatHandoffGrace = 0.75f;

        // Last time a real skilling/combat action produced progress. Passive challenges are
        // gated until you've been idle from these for AmbientIdleSeconds.
        private static float _lastPrimaryTime = -9999f;
        private static float _lastNonCombatPrimaryTime = -9999f;

        // Slots restored from a save look like manual picks (the mod didn't place them this
        // session). Adopt them the first time the mod acts so it can reorganize them.
        private static bool _adopted;

        // The momentary kill-swap the prefix performed this Die() call, released by the postfix.
        // _killTracked is the Kill challenge tracked just to credit the kill; _killBorrowedVictim
        // is the slot lent to it (if any), re-tracked on release so the slots end up unchanged.
        private static ChallengeData _killTracked;
        private static ChallengeData _killBorrowedVictim;
        private static float _lastRecomputeTime = -9999f;
        private static float _lastStaleCheckTime = -9999f;
        private static readonly Dictionary<string, RollingTracker> _trackers = new Dictionary<string, RollingTracker>();

        private class RollingTracker
        {
            private Queue<KeyValuePair<float, double>> _history = new Queue<KeyValuePair<float, double>>();
            private double _lastProgress;
            public float LastProgressTime { get; private set; } = -9999f;

            public double GetRate(float now, float window, double currentProgress)
            {
                if (_history.Count == 0)
                {
                    _lastProgress = currentProgress;
                    LastProgressTime = now;
                }
                else if (currentProgress < _lastProgress)
                {
                    // A tier reset starts a new rate sample and is not inactivity.
                    _history.Clear();
                    _lastProgress = currentProgress;
                    LastProgressTime = now;
                }
                else if (currentProgress > _lastProgress)
                {
                    _lastProgress = currentProgress;
                    LastProgressTime = now;
                }

                // Record a new datapoint if empty or if 0.5s has passed (prevents spamming the queue)
                if (_history.Count == 0 || now - _history.Last().Key > 0.5f)
                {
                    _history.Enqueue(new KeyValuePair<float, double>(now, currentProgress));
                }

                // Drop data older than the window
                while (_history.Count > 0 && now - _history.Peek().Key > window)
                {
                    _history.Dequeue();
                }

                if (_history.Count < 2) return 0.0;

                var oldest = _history.Peek();
                double progressDelta = currentProgress - oldest.Value;
                float timeDelta = now - oldest.Key;

                if (timeDelta <= 0f) return 0.0;
                return Math.Max(0.0, progressDelta / timeDelta);
            }
        }
        //---- Bury recency: track the last time a Bury challenge was credited, so it can share slots with the main action.
        private static float _lastBuryTime = -9999f;
        private static ChallengeData _recentBuryChallenge;

        internal static bool Suppressing;

        internal static void ForceRecomputeNext()
        {
            _currentActionKey = null;
            _combatSignature = null;
        }

        private static void Log(string msg)
        {
            if (Plugin.VerboseLogging.Value) Plugin.Log.LogInfo(msg);
        }

        private static void AdoptExisting(ChallengeManager mgr)
        {
            if (_adopted) return;
            _adopted = true;
            foreach (var t in mgr.TrackedChallenges)
                if (t != null && !Plugin.Locked.Contains(t.challengeId)) _modManaged.Add(t.challengeId);
            Log($"Adopted {_modManaged.Count} pre-existing tracked challenge(s) as mod-managed.");
        }
        private static void HandleBury(ChallengeManager mgr, ChallengeType type, string target)
        {
            ChallengeData c = mgr.GetChallengeByTarget(target, type);
            if (c == null || !IsTrackable(mgr, c)) return;
            AdoptExisting(mgr);

            // The game allows only one Bury challenge at a time. Release an older
            // mod-managed Bury immediately when the active bone target changes;
            // stale cleanup is intentionally slower for ordinary pauses.
            var oldBury = mgr.TrackedChallenges
                .Where(t => t != null && t.type == ChallengeType.Bury &&
                    t.challengeId != c.challengeId && _modManaged.Contains(t.challengeId) &&
                    !Plugin.Locked.Contains(t.challengeId))
                .ToList();
            if (oldBury.Count > 0)
            {
                DoSuppressed(() =>
                {
                    foreach (var old in oldBury)
                    {
                        if (mgr.IsTracked(old.challengeId)) mgr.Abandon(old);
                        _modManaged.Remove(old.challengeId);
                        _secondarySeen.Remove(old.challengeId);
                        Log($"  replace old Bury challenge: {old.challengeId}");
                    }
                });
            }

            _lastBuryTime = Time.unscaledTime;
            _recentBuryChallenge = c;
            _secondarySeen[c.challengeId] = Time.unscaledTime;

            // If we have a main action running, re-trigger it so it pulls in the Bury challenge
            if (!string.IsNullOrEmpty(_currentActionKey))
            {
                string[] parts = _currentActionKey.Split(':');
                if (parts.Length == 2 && Enum.TryParse(parts[0], out ChallengeType mainType))
                {
                    _currentActionKey = null; // Force a recompute
                    ChallengeData mainAction = mgr.GetChallengeByTarget(parts[1], mainType);
                    HandleAction(mgr, mainType, parts[1], mainAction?.skill);
                }
            }
            else
            {
                // No main action? Act like a standard action.
                HandleAction(mgr, type, target, c.skill);
            }
        }


        // ---- EMPIRICAL ETA CALCULATION ----
        // Instead of calculating a raw percentage (which is skewed by damage vs hit count),
        // we calculate Estimated Time to Completion (ETA) in seconds using the rolling tracker.
        private static double GetETA(ChallengeManager mgr, ChallengeData c)
        {
            // Track by the absolute Challenge ID, eliminating all naming mismatches
            string trackerKey = c.challengeId;
            if (!_trackers.TryGetValue(trackerKey, out var tracker))
            {
                tracker = new RollingTracker();
                _trackers[trackerKey] = tracker;
            }

            double progress = mgr.GetProgress(c.challengeId);
            double rate = tracker.GetRate(Time.unscaledTime, Plugin.RollingWindowSeconds.Value, progress);

            if (rate <= 0.0) return double.MaxValue; // Stalled or cold start

            double required = 0.0;
            if (mgr.IsRepeatable(c.challengeId))
            {
                var tier = c.LastTier;
                int rc = Math.Min(mgr.GetRepeatCount(c.challengeId), 20);
                required = tier != null ? ChallengeManager.ComputeRepeatableRequirement(tier.requiredAmount, rc) : 0.0;
            }
            else
            {
                var tier = c.GetTier(mgr.GetCurrentTierIndex(c.challengeId));
                required = tier != null ? tier.requiredAmount : 0.0;
            }

            double remaining = Math.Max(required - progress, 0.0);
            return remaining / rate; // ETA in seconds
        }

        private static bool IsLowPriority(ChallengeData c) => Plugin.LowPriorityTypes.Contains(c.type);

        // ---- REVISED PRIORITIZATION ----
        // Order best-first: non-trickle types first, then Rank 10 prioritization, then nearest ETA.
        private static List<ChallengeData> Prioritize(ChallengeManager mgr, IEnumerable<ChallengeData> items)
        {
            var q = items.OrderByDescending(c => !IsLowPriority(c));

            if (Plugin.PreferNearestCompletion.Value)
            {
                q = q.ThenByDescending(c => !mgr.IsRepeatable(c.challengeId)) // 1. Base tiers (1-10) prioritized over repeatables
                     .ThenBy(c => GetETA(mgr, c));                            // 2. Lowest ETA (fastest to finish) prioritized first
            }

            return q.ToList();
        }

        // Lock/unlock the challenges currently in your slots (persisted across restarts).
        internal static void ToggleLockCurrent()
        {
            var mgr = ChallengeManager.Instance;
            if (mgr == null) return;
            var current = mgr.TrackedChallenges.Where(t => t != null).Select(t => t.challengeId).ToList();
            if (current.Count == 0) { mgr.ShowMessage("No challenges to lock."); return; }

            bool allLocked = current.All(id => Plugin.Locked.Contains(id));
            if (allLocked)
            {
                foreach (var id in current) Plugin.Locked.Remove(id);
                mgr.ShowMessage($"<color=#FFCC66>Unlocked</color> {current.Count} challenge(s) — auto-swap resumed.");
            }
            else
            {
                foreach (var id in current) { Plugin.Locked.Add(id); _modManaged.Remove(id); }
                mgr.ShowMessage($"<color=#66CCFF>Locked</color> {current.Count} challenge(s) — the mod won't change these.");
            }
            Plugin.PersistLocked();
            _currentActionKey = null;
            _combatSignature = null;
        }

        // ---- Mute swap-generated popups --------------------------------------------
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ChallengeManager), nameof(ChallengeManager.ShowMessage))]
        private static bool ShowMessage_Prefix()
        {
            return !(Suppressing && Plugin.SuppressNotifications.Value);
        }

        // ---- Save load: reset per-session state + flag the save as modded ----------
        // The game reloads the scene when switching saves/characters, destroying the
        // ChallengeManager while this plugin (and its static state) persists. Without a
        // reset, the previous character's mod-managed IDs, adopted flag, and combat
        // recency would leak into the new one and drive wrong keep/evict decisions.
        // LoadPlayerData runs exactly once per character load (playerDataManager.Start),
        // so it's the correct reset point. SetModded is idempotent and persists the flag;
        // patching the load makes it stick (setting it earlier is overwritten by the save's
        // own "IsModded" read).
        [HarmonyPostfix]
        [HarmonyPatch(typeof(playerDataManager), nameof(playerDataManager.LoadPlayerData))]
        private static void LoadPlayerData_Postfix(playerDataManager __instance)
        {
            ResetSessionState();
            try { __instance?.SetModded(); }
            catch (Exception ex) { Plugin.Log.LogError("SetModded failed: " + ex); }
        }

        // Drop all per-character session state so a newly loaded save starts clean.
        internal static void ResetSessionState()
        {
            _currentActionKey = null;
            _combatSignature = null;
            _combatSeen.Clear();
            _secondarySeen.Clear();
            _primaryManagedIds.Clear();
            _modManaged.Clear();
            _ladderCache.Clear();
            _trackers.Clear();
            _lastStaleCheckTime = -9999f;
            _adopted = false;
            _lastPrimaryTime = -9999f;
            _lastNonCombatPrimaryTime = -9999f;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ChallengeManager), "AddProgressInternal")]
        private static void AddProgressInternal_Postfix(ChallengeManager __instance,
             ChallengeType type, string target, double amount, string skill, string category)
        {
            try
            {
                if (!Plugin.ModEnabled.Value) return;
                if (amount <= 0.0 || string.IsNullOrEmpty(target)) return;
                if (__instance.TutorialLockActive) return;

                if (type == ChallengeType.Kill)
                    return; // kills are owned by the Die() hook — don't recompute here

                bool isCombat = Plugin.CombatTypes.Contains(type);
                bool isBury = Plugin.ConcurrentBury.Value && type.ToString() == "Bury";
                bool isAction = Plugin.ActionTypes.Contains(type);
                if (isCombat || (isAction && !IsSecondaryActivity(type))) _lastPrimaryTime = Time.unscaledTime;

                if (isCombat)
                    HandleCombat(__instance, type, target, skill);
                else if (isBury)
                    HandleBury(__instance, type, target);
                else if (isAction)
                    HandleAction(__instance, type, target, skill);
                else if (Plugin.FillEmptyWithAmbient.Value)
                    HandleAmbient(__instance, type, target);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("AutoChallengeSwap error: " + ex);
            }
        }
        // ---- A tracked challenge just finished a tier -------------------------------
        // On tier completion the game REMOVES the challenge from your slots unless it can
        // auto-progress it (ChallengeManager.CompleteTier: _tracked.RemoveAll(...)). This is
        // the norm under RespectAutoProgress: the tier advances past what your Auto Progress
        // upgrade covers, so the game frees the slot. HandleAction/HandleCombat short-circuit
        // on an unchanged action key, so without this the freed slot sits empty until you
        // switch activities (or toggle a setting). Invalidate the cached keys here so the very
        // next progress event refills. This postfix runs BEFORE AddProgressInternal_Postfix in
        // the same call stack (CompleteTier is called from inside AddProgressInternal), so the
        // same smithing/combat tick that completed the tier immediately recomputes the slots.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ChallengeManager), "CompleteTier")]
        private static void CompleteTier_Postfix()
        {
            if (!Plugin.ModEnabled.Value) return;
            ForceRecomputeNext();
        }

        // ---- Kill credit: track the dying enemy's Kill challenge just before Die() credits it
        [HarmonyPrefix]
        [HarmonyPatch(typeof(BasicEnemy), "Die")]
        private static void Die_Prefix(BasicEnemy __instance)
        {
            try
            {
                if (!Plugin.ModEnabled.Value || !Plugin.KillSwapAtDeath.Value) return;
                var mgr = ChallengeManager.Instance;
                if (mgr == null || mgr.TutorialLockActive) return;
                if (__instance == null || __instance.GetCurrentHealth() > 0f) return; // not actually dying

                string name = __instance.gameObject.name;
                // Every creature has 4 kill variants (base / Superior / Golden / Corrupted),
                // and the game credits only the challenge whose category matches the exact
                // variant killed. Pre-track by name AND category so the right one counts.
                ChallengeData kill = FindKillChallenge(name, KillCategory(__instance));
                if (kill == null || !IsTrackable(mgr, kill)) return;
                if (mgr.IsTracked(kill.challengeId)) return;
                if (mgr.GetConflictingTracked(kill) != null) return;
                AdoptExisting(mgr);

                DoSuppressed(() =>
                {
                    ChallengeData victim = null;
                    if (mgr.TrackedCount >= mgr.MaxTrackedCount)
                    {
                        victim = PickKillBorrow(mgr);
                        if (victim == null) return; // only manual picks left, respect them
                        mgr.Abandon(victim);
                        _modManaged.Remove(victim.challengeId);
                    }
                    if (mgr.TryTrack(kill))
                    {
                        _modManaged.Add(kill.challengeId);
                        // Remember what to undo in the postfix once Die() has credited the kill.
                        _killTracked = kill;
                        _killBorrowedVictim = victim;
                        // Force the momentary kill onto the dashboard so it registers visually!
                        _dashboardHistory[kill.challengeId] = Time.unscaledTime;
                    }
                    else if (victim != null)
                    {
                        // Track failed after we borrowed: put the victim straight back so its
                        // slot isn't stranded (the old code leaned on a later recompute for this).
                        if (mgr.TryTrack(victim)) _modManaged.Add(victim.challengeId);
                    }
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Kill-swap error: " + ex);
            }
        }

        // ---- Kill credited: release the momentary slot the prefix borrowed -----------
        // Die() credits the kill synchronously (BasicEnemy.Die -> ChallengeManager.AddProgress),
        // so by this postfix the kill has already counted. Undo the swap right here, in the same
        // Die() call, instead of waiting for the next combat/action event. That delay was the turbo
        // bug: at high speed enemies die faster than the next event fires, so the borrowed slot
        // stayed occupied and rapid back-to-back kills found no slot to borrow and were skipped.
        // Releasing now frees the slot instantly, so every kill in a burst gets its moment.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(BasicEnemy), "Die")]
        private static void Die_Postfix()
        {
            var kill = _killTracked;
            if (kill == null) return; // prefix didn't swap on this death
            var victim = _killBorrowedVictim;
            _killTracked = null;
            _killBorrowedVictim = null;

            var mgr = ChallengeManager.Instance;
            if (mgr == null) return;
            try
            {
                DoSuppressed(() =>
                {
                    // Drop the momentary kill track (it was only there to make the kill count).
                    if (mgr.IsTracked(kill.challengeId))
                    {
                        mgr.Abandon(kill);
                        _modManaged.Remove(kill.challengeId);
                    }
                    // Restore the exact slot we borrowed, so the tracked set is unchanged overall.
                    if (victim != null && !mgr.IsTracked(victim.challengeId) &&
                        mgr.GetConflictingTracked(victim) == null &&
                        mgr.TrackedCount < mgr.MaxTrackedCount &&
                        mgr.TryTrack(victim))
                        _modManaged.Add(victim.challengeId);
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Kill-swap restore error: " + ex);
            }
        }

        // Choose which slot to lend to a kill: the pinned Total XP first, else the
        // slot with the longest ETA, else any mod-managed slot.
        private static ChallengeData PickKillBorrow(ChallengeManager mgr)
        {
            ChallengeData total = null, safestToBorrow = null;
            double highestETA = -1.0;

            foreach (var t in mgr.TrackedChallenges)
            {
                if (t == null || !_modManaged.Contains(t.challengeId)) continue; // never borrow locked/manual
                if (t.type == ChallengeType.Experience &&
                    string.Equals(t.targetItemName, "Total Experience", StringComparison.OrdinalIgnoreCase))
                    total = t;

                // We want to briefly interrupt the challenge that will take the LONGEST to finish (highest ETA)
                double eta = GetETA(mgr, t);
                if (eta > highestETA) { highestETA = eta; safestToBorrow = t; }
            }

            return total ?? safestToBorrow; // prefer lending the Total XP slot, else the one furthest from completion
        }

        // ---- Combat: keep the actively-progressing Hit/Damage challenges tracked -----
        private static void HandleCombat(ChallengeManager mgr, ChallengeType type, string target, string skill)
        {
            if (!string.IsNullOrEmpty(_currentActionKey) &&
                Time.unscaledTime - _lastNonCombatPrimaryTime < CombatHandoffGrace)
            {
                Log($"Combat callback ignored during activity handoff: {type}/{target}/{skill}");
                return;
            }

            ChallengeData c = FindChallenge(type, target, skill);
            if (c == null) { Log($"Combat: no challenge for {type}/{target}/{skill}"); return; }
            if (!IsTrackable(mgr, c)) { Log($"Combat: '{c.challengeId}' not trackable (excluded/completed)"); return; }
            AdoptExisting(mgr);

            float now = Time.unscaledTime;
            _combatSeen[c.challengeId] = now;

            // Active combat challenges = those seen within the window.
            var active = _combatSeen
                .Where(kv => now - kv.Value <= CombatWindow)
                .Select(kv => Plugin.ById.TryGetValue(kv.Key, out var cc) ? cc : null)
                .Where(cc => cc != null && IsTrackable(mgr, cc))
                .ToList();

            if (Plugin.PinTotalXP.Value && !Plugin.DropTotalXpInCombat.Value)
            {
                ChallengeData total = mgr.GetChallengeByTarget("Total Experience", ChallengeType.Experience);
                if (total != null && IsTrackable(mgr, total)) active.Add(total);
            }

            if (active.Count == 0) return;

            // Rank so the best challenges win contested slots.
            var desired = Prioritize(mgr, active);
            var newPrimaryIds = new HashSet<string>(
                active.Where(c => IsPrimaryChallenge(c.type)).Select(c => c.challengeId));

            // Passive background skills (e.g. SoulBinding) fill any slot combat leaves open.
            AppendBackgroundFills(mgr, desired);

            string sig = string.Join(",", desired.Select(d => d.challengeId));

            // ---- UI THROTTLE ----
            // Prevents the tracker UI from visibly flickering back and forth between challenges
            // that have very similar ETAs. Only recompute and swap slots when the interval expires.
            if (sig == _combatSignature && Time.unscaledTime - _lastRecomputeTime < Plugin.UpdateIntervalSeconds.Value) return;

            _lastRecomputeTime = Time.unscaledTime;
            _combatSignature = sig;
            _currentActionKey = null; // leaving/!action — next real action will recompute

            Log($"Combat recompute → [{string.Join(", ", desired.Select(d => d.challengeId))}]");
            ApplyDesired(mgr, desired, true, _primaryManagedIds);
            _primaryManagedIds.Clear();
            foreach (var id in newPrimaryIds) _primaryManagedIds.Add(id);
        }

        // An intentional action (mining an ore, chopping a tree, ...) → recompute slots.
        private static void HandleAction(ChallengeManager mgr, ChallengeType type, string target, string skill)
        {
            string key = type + ":" + target;
            bool isSecondary = IsSecondaryActivity(type);
            bool isSameAction = !isSecondary && key == _currentActionKey;

            // ---- UI THROTTLE ----
            // Instead of returning immediately if the action is the same, we check if enough time
            // has passed. This allows the rolling window ETA to shift priorities smoothly
            // without causing constant UI flickering on every single gathering tick.
            if (isSameAction && Time.unscaledTime - _lastRecomputeTime < Plugin.UpdateIntervalSeconds.Value) return;

            _lastRecomputeTime = Time.unscaledTime;

            ChallengeData action = IsSoulBindingLadderAction(type)
                ? FindChallenge(type, target, skill)
                : mgr.GetChallengeByTarget(target, type);
            if (action == null)
            {
                if (type == ChallengeType.Experience && Plugin.FillEmptyWithAmbient.Value)
                    HandleAmbient(mgr, type, target);
                return;
            }
            AdoptExisting(mgr);

            var desired = new List<ChallengeData>();
            var newPrimaryIds = new HashSet<string>();
            if (isSecondary)
            {
                _secondarySeen[action.challengeId] = Time.unscaledTime;

                // Keep the primary activity at the front. Secondary activity challenges
                // share the remaining budget and never replace the primary action.
                if (!string.IsNullOrEmpty(_currentActionKey))
                {
                    string[] primaryParts = _currentActionKey.Split(':');
                    if (primaryParts.Length == 2 && Enum.TryParse(primaryParts[0], out ChallengeType primaryType))
                    {
                        ChallengeData primary = mgr.GetChallengeByTarget(primaryParts[1], primaryType);
                        AddIfTrackable(mgr, primary, desired);
                        if (primary != null && !string.IsNullOrEmpty(primary.skill))
                            AddIfTrackable(mgr, mgr.GetChallengeByTarget(primary.skill, ChallengeType.Experience), desired);
                    }
                }
                else
                {
                    foreach (var combat in _combatSeen
                        .Where(kv => Time.unscaledTime - kv.Value <= CombatWindow)
                        .Select(kv => Plugin.ById.TryGetValue(kv.Key, out var c) ? c : null)
                        .Where(c => c != null && IsTrackable(mgr, c)))
                        AddIfTrackable(mgr, combat, desired);
                }

                foreach (var secondary in _secondarySeen
                    .Where(kv => Time.unscaledTime - kv.Value <= SecondaryWindow)
                    .Select(kv => Plugin.ById.TryGetValue(kv.Key, out var c) ? c : null)
                    .Where(c => c != null && IsTrackable(mgr, c)))
                    AddIfTrackable(mgr, secondary, desired);

                // Secondary activity must not dislodge passive devotion/progression
                // challenges that are already being tracked. They are not in the
                // activity cache, but Bury and SoulBinding progress share the same
                // limited tracker slots.
                foreach (var tracked in mgr.TrackedChallenges
                    .Where(t => t != null && t.type == ChallengeType.Experience &&
                        _modManaged.Contains(t.challengeId) && IsFillable(mgr, t)))
                    AddIfTrackable(mgr, tracked, desired);

                if (desired.Count == 0)
                    AddIfTrackable(mgr, action, desired);
            }
            else
            {
                AddIfTrackable(mgr, action, desired);
                newPrimaryIds.Add(action.challengeId);
                if (!string.IsNullOrEmpty(action.skill))
                {
                    ChallengeData skillChallenge = mgr.GetChallengeByTarget(action.skill, ChallengeType.Experience);
                    AddIfTrackable(mgr, skillChallenge, desired);
                    if (skillChallenge != null) newPrimaryIds.Add(skillChallenge.challengeId);
                }
            }

            if (!isSecondary)
            {
                foreach (var secondary in _secondarySeen
                    .Where(kv => Time.unscaledTime - kv.Value <= SecondaryWindow)
                    .Select(kv => Plugin.ById.TryGetValue(kv.Key, out var c) ? c : null)
                    .Where(c => c != null && IsTrackable(mgr, c)))
                    AddIfTrackable(mgr, secondary, desired);
            }

            // Total XP is always offered LAST (lowest priority). When PinTotalXP is on it's
            // effectively guaranteed a slot; when off it still fills a genuinely open slot but
            // always yields to the real action/skill challenges above it (ApplyDesired fills
            // only within free budget and won't evict manual picks).
            AddIfTrackable(mgr, mgr.GetChallengeByTarget("Total Experience", ChallengeType.Experience), desired);

            // Fill any slot still open after the activity's own challenges with passive
            // background skills (e.g. SoulBinding). Lowest priority, free-budget only.
            AppendBackgroundFills(mgr, desired);

            if (desired.Count == 0) return;

            if (!isSecondary)
            {
                _lastNonCombatPrimaryTime = Time.unscaledTime;
                _combatSeen.Clear();
                _currentActionKey = key;
                Log($"Primary activity → {key}; clearing previous primary bundle.");
            }
            _combatSignature = null;
            ApplyDesired(mgr, desired, !isSecondary, _primaryManagedIds);
            if (!isSecondary)
            {
                _primaryManagedIds.Clear();
                foreach (var id in newPrimaryIds) _primaryManagedIds.Add(id);
            }
        }

        // Passive progress (movement, off-skill XP): only fill empty slots, never evict, and
        // only once you've been idle from real activities for AmbientIdleSeconds.
        private static void HandleAmbient(ChallengeManager mgr, ChallengeType type, string target)
        {
            // Background-fill skills (e.g. SoulBinding) skip the idle wait — they progress
            // passively and never compete with what you're actively doing.
            bool isBackground = type == ChallengeType.Experience && Plugin.BackgroundFillSkills.Contains(target);
            if (!isBackground && Time.unscaledTime - _lastPrimaryTime < Plugin.AmbientIdleSeconds.Value) return;

            ChallengeData c = mgr.GetChallengeByTarget(target, type);
            if (c == null) return;
            // Background fill bypasses the per-skill exclusion (listing it is the opt-in);
            // everything else must pass the normal trackable test.
            if (isBackground ? !IsFillable(mgr, c) : !IsTrackable(mgr, c)) return;
            if (mgr.IsTracked(c.challengeId)) return;
            if (mgr.GetConflictingTracked(c) != null) return;

            if (mgr.TrackedCount >= mgr.MaxTrackedCount) return;
            DoSuppressed(() => { if (mgr.TryTrack(c)) _modManaged.Add(c.challengeId); });
        }

        // The XP challenges for the configured background-fill skills, in list order, that are
        // currently fillable and not already in `desired`. Appended as lowest priority so they
        // only ever land in a genuinely open slot (ApplyDesired fills within free budget).
        private static void AppendBackgroundFills(ChallengeManager mgr, List<ChallengeData> desired)
        {
            if (Plugin.BackgroundFillSkills.Count == 0) return;
            var have = new HashSet<string>(desired.Select(d => d.challengeId));
            foreach (string skill in Plugin.BackgroundFillSkills)
            {
                var c = mgr.GetChallengeByTarget(skill, ChallengeType.Experience);
                if (c != null && IsFillable(mgr, c) && have.Add(c.challengeId))
                    desired.Add(c);
            }
        }

        // Remove only mod-managed challenges that have stopped receiving progress. Locked and
        // manually tracked challenges remain untouched, regardless of the timeout.
        internal static void DropStaleTracked()
        {
            float timeout = Plugin.DropUntracked != null ? Plugin.DropUntracked.Value : 0f;
            if (timeout <= 0f || Time.unscaledTime - _lastStaleCheckTime < 1f) return;

            var mgr = ChallengeManager.Instance;
            if (mgr == null) return;
            _lastStaleCheckTime = Time.unscaledTime;
            AdoptExisting(mgr);

            float now = Time.unscaledTime;
            var stale = new List<ChallengeData>();
            foreach (var tracked in mgr.TrackedChallenges)
            {
                if (tracked == null || !_modManaged.Contains(tracked.challengeId) ||
                    Plugin.Locked.Contains(tracked.challengeId)) continue;

                if (!_trackers.TryGetValue(tracked.challengeId, out var tracker))
                {
                    tracker = new RollingTracker();
                    _trackers[tracked.challengeId] = tracker;
                }

                tracker.GetRate(now, Plugin.RollingWindowSeconds.Value, mgr.GetProgress(tracked.challengeId));
                if (now - tracker.LastProgressTime >= timeout)
                    stale.Add(tracked);
            }

            if (stale.Count == 0) return;
            DoSuppressed(() =>
            {
                foreach (var tracked in stale)
                {
                    if (!mgr.IsTracked(tracked.challengeId)) continue;
                    mgr.Abandon(tracked);
                    _modManaged.Remove(tracked.challengeId);
                    Log($"  abandon stale challenge: {tracked.challengeId}");
                }
            });
        }

        // Make the tracked set match `desired` (priority order), within budget, without
        // disturbing manual picks or prematurely dumping active progress during pauses.
        private static void ApplyDesired(ChallengeManager mgr, List<ChallengeData> desired, bool replacePrimary,
            ISet<string> previousPrimaryIds)
        {
            var desiredIds = new HashSet<string>(desired.Select(d => d.challengeId));
            var currentTracked = mgr.TrackedChallenges.Where(t => t != null).ToList();

            DoSuppressed(() =>
            {
                // STICKY BEHAVIOR: Only abandon an item if it's NOT in desired AND 
                // we actually need its slot for something higher priority, OR if it's completely irrelevant.
                // To prevent frantic dropping, we let current items stay unless the list needs to make room.
                foreach (var t in currentTracked)
                {
                    if (desiredIds.Contains(t.challengeId)) continue;
                    if (Plugin.Locked.Contains(t.challengeId)) { Log($"  keep (locked): {t.challengeId}"); continue; }
                    if (!_modManaged.Contains(t.challengeId)) { Log($"  keep (manual): {t.challengeId}"); continue; }

                    if (replacePrimary && (IsPrimaryChallenge(t.type) || previousPrimaryIds.Contains(t.challengeId)))
                    {
                        mgr.Abandon(t);
                        _modManaged.Remove(t.challengeId);
                        Log($"  replace old primary challenge: {t.challengeId}");
                        continue;
                    }

                    // If we have free space, don't drop anything just because the action key paused for a second!
                    if (mgr.TrackedCount < mgr.MaxTrackedCount) continue;

                    // Only abandon if a desired item is genuinely competing for this space and has higher priority
                    mgr.Abandon(t);
                    _modManaged.Remove(t.challengeId);
                    Log($"  abandon to make room: {t.challengeId}");
                }

                // Add desired items into any available slots
                foreach (var d in desired)
                {
                    if (mgr.IsTracked(d.challengeId)) continue;
                    if (mgr.GetConflictingTracked(d) != null) { Log($"  conflict, skip: {d.challengeId}"); continue; }

                    if (mgr.TrackedCount >= mgr.MaxTrackedCount)
                    {
                        if (!Plugin.EvictManualChallenges.Value) { Log($"  full (manual slots protected), can't add: {d.challengeId}"); break; }

                        // Find the lowest priority victim currently tracked to evict
                        var victim = currentTracked.FirstOrDefault(t =>
                            t != null && !desiredIds.Contains(t.challengeId) && !Plugin.Locked.Contains(t.challengeId));

                        if (victim == null) break;
                        mgr.Abandon(victim);
                        _modManaged.Remove(victim.challengeId);
                        Log($"  evict to track desired: {victim.challengeId}");
                    }

                    if (mgr.TryTrack(d)) { _modManaged.Add(d.challengeId); Log($"  track: {d.challengeId}"); }
                    else Log($"  TryTrack FAILED: {d.challengeId}");
                }
            });
        }

        // Combat challenges form a ladder that shares a category+skill: e.g. every "Deal Ranged
        // Damage" challenge is type=Damage, category="Damage", skill="Ranged", differing only by
        // the skill level it unlocks at (Lvl 1, 26, 51, ...). The game credits progress to ALL
        // tracked matches; this decides which one to track. Per design we climb the ladder: track
        // the HIGHEST challenge the player has UNLOCKED (so as new rungs unlock the mod moves up
        // to them, chasing the biggest long-term payout), preferring one that still has tiers left
        // over a maxed/repeatable one. Locked challenges are never returned, so the mod can't grant
        // progress the player hasn't earned. (The old logic returned the FIRST category+skill match
        // and then camped/looped it forever — it never advanced to higher siblings as they unlocked.)
        private static ChallengeData FindChallenge(ChallengeType type, string target, string skill)
        {
            if (Plugin.AllChallenges == null)
                return ChallengeManager.Instance?.GetChallengeByTarget(target, type);

            var mgr = ChallengeManager.Instance;
            var pdm = playerDataManager.Instance;

            ChallengeData bestIncomplete = null, bestRepeatable = null;
            double lowestRepeatableRemaining = double.MaxValue;
            double lowestIncompleteRemaining = double.MaxValue;

            foreach (var c in GetLadder(type, target, skill))
            {
                if (!ChallengeUIManager.MeetsLevelRequirement(pdm, c)) continue;
                if (mgr != null && !IsTrackable(mgr, c)) continue;

                double progress = mgr.GetProgress(c.challengeId);
                TierData tier;
                double required = 0.0;

                if (mgr.IsRepeatable(c.challengeId))
                {
                    tier = c.LastTier;
                    int rc = Math.Min(mgr.GetRepeatCount(c.challengeId), 20);
                    required = tier != null ? ChallengeManager.ComputeRepeatableRequirement(tier.requiredAmount, rc) : 0.0;

                    double remaining = Math.Max(required - progress, 0.0);
                    // Prefer the repeatable with the LEAST work remaining (closest to finishing / fastest tier loop)
                    if (remaining < lowestRepeatableRemaining)
                    {
                        lowestRepeatableRemaining = remaining;
                        bestRepeatable = c;
                    }
                }
                else
                {
                    tier = c.GetTier(mgr.GetCurrentTierIndex(c.challengeId));
                    required = tier != null ? tier.requiredAmount : 0.0;
                    double remaining = Math.Max(required - progress, 0.0);

                    if (remaining < lowestIncompleteRemaining)
                    {
                        lowestIncompleteRemaining = remaining;
                        bestIncomplete = c;
                    }
                }
            }
            return bestIncomplete ?? bestRepeatable;
        }

        // All challenges sharing a (type, category/target, skill) ladder. The membership never
        // changes during a session (it's static game data), so we scan the full list once per
        // ladder and reuse it — the per-hit work then only touches the ~12 siblings, not every
        // challenge in the game. Cleared on save load (ResetSessionState) for safety.
        private static readonly Dictionary<string, List<ChallengeData>> _ladderCache =
            new Dictionary<string, List<ChallengeData>>();

        private static List<ChallengeData> GetLadder(ChallengeType type, string target, string skill)
        {
            string key = (int)type + "|" + (target ?? "") + "|" + (skill ?? "");
            if (_ladderCache.TryGetValue(key, out var list)) return list;

            list = new List<ChallengeData>();
            var all = Plugin.AllChallenges;
            if (all != null)
                foreach (var c in all)
                {
                    if (c == null || c.type != type || !NameMatches(c, target)) continue;
                    // Combat is style-specific (melee Hit=Attack/Damage=Strength, ranged=Ranged,
                    // magic=Magic); only match the skill that produced this progress. Mitigation
                    // passes skill=null and category-only challenges have empty skill — both match.
                    if (!string.IsNullOrEmpty(skill) && !string.IsNullOrEmpty(c.skill) &&
                        !c.skill.Equals(skill, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(c);
                }
            _ladderCache[key] = list;
            return list;
        }

        // The kill category the game will credit — mirrors BasicEnemy.GetKillCategory exactly.
        // "Enemy"/"Boss" for base, plus "_Superior"/"_Golden"/"_Corrupted" for rare variants.
        private static string KillCategory(BasicEnemy enemy)
        {
            string baseCat = enemy.bossMessage ? "Boss" : "Enemy";
            switch (enemy.SuperiorType)
            {
                case SuperiorType.Superior: return baseCat + "_Superior";
                case SuperiorType.Golden: return baseCat + "_Golden";
                case SuperiorType.Corrupted: return baseCat + "_Corrupted";
                default: return baseCat;
            }
        }

        // The Kill challenge matching BOTH the enemy name and the exact kill category, mirroring
        // the game's Matches + MatchesCategory so we pre-track the same challenge Die() will credit.
        private static ChallengeData FindKillChallenge(string name, string category)
        {
            var all = Plugin.AllChallenges;
            if (all == null) return null;
            foreach (var c in all)
            {
                if (c == null || c.type != ChallengeType.Kill) continue;
                if (!NameMatches(c, name)) continue;
                if (!string.Equals(c.category, category, StringComparison.OrdinalIgnoreCase)) continue;
                return c;
            }
            return null;
        }

        // Mirrors ChallengeManager.Matches exactly, including the category fallback that
        // combat challenges (empty targetItemName, category "Accuracy"/"Damage") rely on.
        private static readonly Regex BracketRangeSuffix = new Regex(@"\(\d+-\d+\)$", RegexOptions.Compiled);

        private static bool NameMatches(ChallengeData c, string target)
        {
            if (string.IsNullOrEmpty(target)) return false;
            if (!string.IsNullOrEmpty(c.targetItemName) &&
                c.targetItemName.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.aliases != null)
                foreach (var a in c.aliases)
                    if (!string.IsNullOrEmpty(a) && a.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(c.targetItemName))
                return string.Equals(c.category, target, StringComparison.OrdinalIgnoreCase);
            return BracketRangeSuffix.IsMatch(c.targetItemName) &&
                   string.Equals(c.category, target, StringComparison.OrdinalIgnoreCase);
        }

        private static void AddIfTrackable(ChallengeManager mgr, ChallengeData c, List<ChallengeData> list)
        {
            if (c != null && IsTrackable(mgr, c)) list.Add(c);
        }

        private static bool IsTrackable(ChallengeManager mgr, ChallengeData c)
        {
            if (IsExcluded(c)) return false;
            var pdm = playerDataManager.Instance;
            if (pdm == null || !ChallengeUIManager.MeetsLevelRequirement(pdm, c)) return false;
            string id = c.challengeId;
            if (mgr.IsFullyCompleted(id))
            {
                if (!mgr.IsRepeatable(id)) return false;
                if (!Plugin.AutoRepeatables.Value) return false;
            }
            if (!AutoProgressAllows(mgr, c)) return false;
            return true;
        }

        // Like IsTrackable but ignores the per-skill NAME exclusion — used for background-fill
        // skills, whose presence in the BackgroundFillSkills list is itself the opt-in. Still
        // respects type exclusion, completion/repeatable rules, and the Auto Progress depth cap.
        private static bool IsFillable(ChallengeManager mgr, ChallengeData c)
        {
            if (Plugin.ExcludedTypes.Contains(c.type)) return false;
            var pdm = playerDataManager.Instance;
            if (pdm == null || !ChallengeUIManager.MeetsLevelRequirement(pdm, c)) return false;
            string id = c.challengeId;
            if (mgr.IsFullyCompleted(id))
            {
                if (!mgr.IsRepeatable(id)) return false;
                if (!Plugin.AutoRepeatables.Value) return false;
            }
            return AutoProgressAllows(mgr, c);
        }

        // Integrity: don't let the mod auto-track a challenge deeper than the player's purchased
        // "Auto Progress" upgrade would carry it. Tier 1 (index 0) is always allowed; reaching
        // tier index N requires Auto Progress level >= N. Repeatables are always allowed (the
        // game auto-enters those regardless of level).
        private static bool AutoProgressAllows(ChallengeManager mgr, ChallengeData c)
        {
            if (!Plugin.RespectAutoProgress.Value) return true;
            var up = ChallengeAutoProgressUpgrade.Instance;
            if (up == null) return true;
            if (mgr.IsRepeatable(c.challengeId)) return true;
            return mgr.GetCurrentTierIndex(c.challengeId) <= up.AutoProgressLevel;
        }

        private static bool IsExcluded(ChallengeData c)
        {
            if (Plugin.ExcludedTypes.Contains(c.type)) return true;
            if (!IsSoulBindingLadderAction(c.type) && Plugin.IsNameExcluded(c.skill)) return true;
            if (c.type == ChallengeType.Experience && Plugin.IsNameExcluded(c.targetItemName)) return true;
            return false;
        }

        private static bool IsSoulBindingLadderAction(ChallengeType type)
        {
            return type == ChallengeType.AutoSellGold || type == ChallengeType.AutoBank;
        }

        private static bool IsSecondaryActivity(ChallengeType type)
        {
            return type == ChallengeType.Bury || IsSoulBindingLadderAction(type);
        }

        private static bool IsPrimaryChallenge(ChallengeType type)
        {
            return Plugin.CombatTypes.Contains(type) ||
                   (Plugin.ActionTypes.Contains(type) && !IsSecondaryActivity(type));
        }

        private static void DoSuppressed(Action action)
        {
            bool prev = Suppressing;
            Suppressing = true;
            try { action(); }
            finally { Suppressing = prev; }
        }
        // ---- ETA DASHBOARD GENERATOR ----
        // Track when challenges were last active on the dashboard for the 60s cooldown
        // Track when challenges were last active using real-world wall-clock time
        private static readonly Dictionary<string, float> _dashboardHistory = new Dictionary<string, float>();

        public static string GetDashboardText(int count)
        {
            var mgr = ChallengeManager.Instance;
            if (mgr == null) return "Waiting for game...";

            float realTime = Time.unscaledTime; // Uses real-world seconds, ignoring game speed multipliers

            // 1. Keep any currently tracked challenge fresh in history
            foreach (var t in mgr.TrackedChallenges)
            {
                if (t != null)
                {
                    _dashboardHistory[t.challengeId] = realTime;
                }
            }

            string output = "<b><color=#FFCC66>Challenge ETA Tracker</color></b>\n";

            // 2. Build our display list: prioritize currently active tracked challenges first, 
            // then fill remaining slots with recent history up to the user's dashboard size limit.
            var activeIds = mgr.TrackedChallenges.Where(t => t != null).Select(t => t.challengeId).ToList();
            // Get recent history items that aren't currently active, ordered by most recent
            var bufferedIds = _dashboardHistory.Keys
                .Where(id => !activeIds.Contains(id))
                .OrderByDescending(id => _dashboardHistory[id])
                .ToList();

            // DEDUPLICATION: Ensure we only show one entry per base challenge name
            var displayList = new List<string>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in activeIds.Concat(bufferedIds))
            {
                if (!Plugin.ById.TryGetValue(id, out var c)) continue;
                if (mgr.IsFullyCompleted(id) && !mgr.IsRepeatable(id)) continue;

                string displayObjName = ChallengeUIManager.BuildBaseNameText(c);
                bool active = mgr.IsTracked(id);

                // If it's actively in your game tracker, it wins. Otherwise, only add it if 
                // we haven't already added a challenge with this exact name.
                if (active || seenNames.Add(displayObjName))
                {
                    if (active) seenNames.Add(displayObjName);
                    displayList.Add(id);
                }

                if (displayList.Count >= count) break;
            }
            
            // Combine them: active items first, then historical buffer items, capped strictly by size
           //Commenting out var displayList = activeIds.Concat(bufferedIds).Take(count).ToList();

            // Clean up history items that haven't been touched for more than 60 real-world seconds
            var deadKeys = _dashboardHistory.Where(kv => realTime - kv.Value > 60f && !activeIds.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            foreach (var key in deadKeys) _dashboardHistory.Remove(key);

            int added = 0;
            foreach (var id in displayList)
            {
                if (added >= count) break;
                if (!Plugin.ById.TryGetValue(id, out var c)) continue;

                if (mgr.IsFullyCompleted(id) && !mgr.IsRepeatable(id)) continue;

                double eta = GetETA(mgr, c);
                string name = ChallengeUIManager.BuildBaseNameText(c);
                string etaStr;

                if (eta == double.MaxValue || eta < 0) etaStr = "--";
                else if (eta < 60) etaStr = $"{Math.Floor(eta)}s";
                else if (eta < 3600) etaStr = $"{Math.Floor(eta / 60)}m {Math.Floor(eta % 60)}s";
                else etaStr = $"{Math.Floor(eta / 3600)}h {Math.Floor((eta / 60) % 60)}m";

                bool isCurrentlyTracked = mgr.IsTracked(id);
                string color = isCurrentlyTracked ? "#00E5FF" : "#558899"; // Cyan if active, dimmed if in buffer

                output += $"<color={color}>[{etaStr}]</color> <color=#DDDDDD>{name}</color>\n";
                added++;
            }

            if (added == 0) return output + "<size=80%><color=#888888><i>No active challenges...</i></color></size>";
            return output;
        }
    }
    // ---- DRAGGABLE DASHBOARD UI ----
    internal class ETADashboardUI : MonoBehaviour, IDragHandler, IEndDragHandler
    {
        private TextMeshProUGUI _text;
        private RectTransform _rect;
        private float _nextUpdate;

        public static void Create()
        {
            if (!Plugin.ShowFloatingETA.Value) return;

            // Prevent duplicate dashboards
            if (GameObject.Find("BloobsModETADashboard") != null) return;

            var go = new GameObject("BloobsModETADashboard");
            DontDestroyOnLoad(go);

            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 29999; // Top layer, just under the update notice
            var scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            go.AddComponent<GraphicRaycaster>();

            // The draggable panel background with auto-sizing components
            var panel = new GameObject("Panel", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            panel.transform.SetParent(go.transform, false);
            var prt = panel.GetComponent<RectTransform>();

            // Anchor to top left and pull position from the saved config
            prt.anchorMin = prt.anchorMax = new Vector2(0, 1);
            prt.pivot = new Vector2(0, 1);
            prt.anchoredPosition = new Vector2(Plugin.FloatingETAX.Value, Plugin.FloatingETAY.Value);

            panel.GetComponent<Image>().color = new Color(0.07f, 0.09f, 0.13f, 0.94f);

            // Add 12px padding around the text
            var layout = panel.GetComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(12, 12, 12, 12);
            // 'childAlignment' defaults to UpperLeft automatically, so we skip setting it
            // to avoid needing the UnityEngine.TextRenderingModule.dll reference.
            layout.childControlWidth = true;
            layout.childControlHeight = true;

            // Force the panel to shrink-wrap the text
            var fitter = panel.GetComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            // The text block
            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(panel.transform, false);

            var txt = textGo.AddComponent<TextMeshProUGUI>();
            txt.fontSize = Plugin.DashboardTextSize.Value;
            txt.color = Color.white;
            txt.richText = true;
            txt.alignment = TextAlignmentOptions.TopLeft;

            // Inherit native game fonts
            var f = TMP_Settings.defaultFontAsset;
            if (f == null)
            {
                foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
                    if (t != null && t.font != null) { f = t.font; break; }
            }
            if (f != null) txt.font = f;

            var dash = panel.AddComponent<ETADashboardUI>();
            dash._text = txt;
            dash._rect = prt;
        }

        private void Update()
        {
            // Refresh the dashboard text every 1 second
            if (Time.unscaledTime > _nextUpdate)
            {
                _nextUpdate = Time.unscaledTime + 1f;
                _text.text = Patches.GetDashboardText(Plugin.FloatingETACount.Value);
                _text.fontSize = Plugin.DashboardTextSize.Value; // Live update when using the F1 slider
            }
        }

        public void OnDrag(PointerEventData eventData)
        {
            // Move the UI panel with the mouse
            _rect.anchoredPosition += eventData.delta / transform.parent.GetComponent<Canvas>().scaleFactor;
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            // Save the exact position to config so it remembers where you placed it next launch
            Plugin.FloatingETAX.Value = _rect.anchoredPosition.x;
            Plugin.FloatingETAY.Value = _rect.anchoredPosition.y;
        }
    }
    // Read by BepInEx ConfigurationManager via reflection.
    internal sealed class ConfigurationManagerAttributes
    {
        public bool? IsAdvanced;
    }
}
