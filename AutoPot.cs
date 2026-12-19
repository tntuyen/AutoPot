using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using ClickableTransparentOverlay.Win32;
using GameOffsets.Natives;
using ImGuiNET;
using OriathHub;
using OriathHub.RemoteEnums;
using OriathHub.RemoteObjects.Components;
using OriathHub.RemoteObjects.States.InGameStateObjects;
using OriathHub.Utils;

namespace AutoPot
{
    /// <summary>
    ///     Uses flasks automatically when a watched vital drops below a configurable
    ///     percentage.  Checks flask charges and active status before pressing
    ///     (like the Auto HotKey Trigger conditions).
    /// </summary>
    public sealed class AutoPotPlugin : OriathHub.Plugin.PluginBase
    {
        private AutoPotSettings _s = null!;
        private readonly Dictionary<VitalKind, DateTime> _lastUsed = new();

        // ── Auto-disconnect state (per-vital retry + hysteresis against reconnect loops). ──
        private sealed class DiscState
        {
            public bool Armed = true;
            public int Attempts;
            public long LastAttemptMs;
            public string AreaHash = "";
            public bool LoggedBlocked;
        }

        private readonly Dictionary<VitalKind, DiscState> _discState = new();

        private const int AutoDisconnectRearmBuffer = 15;
        private const int MaxDisconnectRetries = 5;
        private const int DisconnectRetryIntervalMs = 200;
        private const int SkillSlot = 3;

        // Key-capture state (only one capture active at a time).
        private CaptureTarget _capturing = CaptureTarget.None;

        private enum CaptureTarget { None, Disconnect, Flask1, Flask2, EsSkill, WardSkill }

        // Cached per-frame player components.
        private bool[]? _flaskActive;
        private Inventory? _flaskInventory;
        private Actor? _actor;

        // Which monster-trigger rules currently have their name in "edit" mode (UI-only, not persisted).
        private readonly HashSet<MonsterTriggerRule> _renamingMonsterRule = new();

        private FileInfo SettingsFile => new(Path.Combine(DllDirectory, "config", "settings.json"));

        public override string Name        => "AutoPot";
        public override string Author      => "kanguru86";
        public override string Description => "Automatically uses flasks when life / ES / mana / ward drops below a threshold.";
        public override string Version     => "1.3.1";

        // ── Lifecycle ──────────────────────────────────────────────────

        public override void OnEnable(bool isGameOpened)
        {
            _s = JsonHelper.CreateOrLoadJsonFile<AutoPotSettings>(SettingsFile);
        }

        public override void OnDisable()
        {
            _capturing = CaptureTarget.None;
            _renamingMonsterRule.Clear();
            _discState.Clear();
        }

        public override void SaveSettings() => JsonHelper.SaveToFile(_s, SettingsFile);

        // ── Logic (runs every frame while in-game) ─────────────────────

        public override void DrawUI()
        {
            if (_s == null) return;
            if (Core.States.GameCurrentState != GameStateTypes.InGameState || Core.States.AreaLoading.IsLoading)
            {
                FinishPendingDisconnects(null);
                return;
            }

            var area = Core.States.InGameStateObject?.CurrentAreaInstance;
            if (area == null) return;

            string areaHash = area.AreaHash ?? "";
            FinishPendingDisconnects(areaHash);

            var player = area.Player;
            if (player == null || !player.IsValid) return;
            if (!player.TryGetComponent<Life>(out var life) || life == null) return;
            if (!life.IsAlive) return;

            // One-time conversion of pre-1.3.0 thresholds (% of unreserved -> % of total).
            bool migrated = MigrateToTotalBase(_s.Life, life.Health);
            migrated |= MigrateToTotalBase(_s.Mana, life.Mana);
            migrated |= MigrateToTotalBase(_s.EnergyShield, life.EnergyShield);
            migrated |= MigrateToTotalBase(_s.Ward, life.Ward);
            if (migrated) SaveSettings();

            // Read Buffs once per frame (used for Grace Period detection and flask-active checks).
            _flaskActive = null;
            bool inGracePeriod = false;
            if (player.TryGetComponent<Buffs>(out var buffs) && buffs != null)
            {
                _flaskActive = buffs.FlaskActive;
                inGracePeriod = HasGracePeriod(buffs);
            }

            // Auto-disconnect does not send keystrokes, so run it regardless of window focus or open UI panels
            // (skip firing during grace period or in towns/hideouts, while still updating re-arm).
            var areaDetails = Core.States.InGameStateObject?.CurrentWorldInstance?.AreaDetails;
            string areaName = areaDetails?.Name ?? "";
            string? blockReason = inGracePeriod
                ? "grace period"
                : areaDetails == null
                    ? "area details unavailable"
                    : (areaDetails.IsTown || areaDetails.IsHideout)
                        ? $"safe zone ({areaName})"
                        : null;

            if (ProcessAutoDisconnect(VitalKind.Life,         _s.Life,         life.Health,       blockReason, areaHash, areaName) ||
                ProcessAutoDisconnect(VitalKind.Mana,         _s.Mana,         life.Mana,         blockReason, areaHash, areaName) ||
                ProcessAutoDisconnect(VitalKind.EnergyShield, _s.EnergyShield, life.EnergyShield, blockReason, areaHash, areaName) ||
                ProcessAutoDisconnect(VitalKind.Ward,         _s.Ward,         life.Ward,         blockReason, areaHash, areaName))
            {
                return;
            }

            // Need game OR overlay in foreground for overlay/manual disconnect hotkey to work.
            if (!FocusHelper.IsGameOrOverlayForeground()) return;

            // Global disconnect hotkey.
            if (!IsKeyUnset(_s.DisconnectKey) &&
                HotkeyHelper.IsPressedAndNotTimeout(_s.DisconnectKey, 1000))
            {
                MiscHelper.KillTCPConnectionForProcess(Core.Process.Pid);
                return;
            }

            // Overlay
            if (_s.ShowOverlay)
            {
                DrawOverlay(life, _s);
            }

            // Range-test circles — visual only, so these show even without strict game
            // foreground (lets you tweak Range while looking at the settings panel).
            DrawMonsterRangeCircles(player);

            // Pause automatic flask / skill / proximity actions while invulnerable in Grace Period
            // so AutoPot never breaks invulnerability on zone-in or after a disconnect.
            if (inGracePeriod) return;

            // Flask / skill pressing requires the GAME itself to be foreground (keys are sent to game).
            if (!Core.Process.Foreground) return;
            if (Core.States.InGameStateObject!.GameUi.IsAnyLargePanelOpen) return;

            // Cache remaining per-frame player components.
            _actor = null;
            if (player.TryGetComponent<Actor>(out var actor) && actor != null)
            {
                _actor = actor;
            }

            _flaskInventory = null;
            var serverData = area.ServerDataObject;
            if (serverData != null)
            {
                _flaskInventory = serverData.FlaskInventory;
            }

            ProcessVital(VitalKind.Life,         _s.Life,         life.Health);
            ProcessVital(VitalKind.Mana,         _s.Mana,         life.Mana);
            ProcessVital(VitalKind.EnergyShield, _s.EnergyShield, life.EnergyShield);
            ProcessVital(VitalKind.Ward,         _s.Ward,         life.Ward);

            foreach (var rule in _s.MonsterTriggers)
            {
                ProcessMonsterTrigger(rule, area, player);
            }
        }

        private static void DrawOverlay(Life life, AutoPotSettings s)
        {
            ImGui.SetNextWindowPos(new Vector2(10, 10), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.6f);
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize |
                        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;

            if (ImGui.Begin("AutoPot_Overlay", flags))
            {
                DrawOverlayLine("HP",   life.Health,       s.Life,         new Vector4(1f, 0.3f, 0.3f, 1f));
                DrawOverlayLine("MP",   life.Mana,         s.Mana,         new Vector4(0.3f, 0.5f, 1f, 1f));
                DrawOverlayLine("ES",   life.EnergyShield, s.EnergyShield, new Vector4(0.3f, 0.85f, 0.85f, 1f));
                DrawOverlayLine("Ward", life.Ward,         s.Ward,         new Vector4(0.7f, 0.7f, 0.7f, 1f));
            }

            ImGui.End();
        }

        private static void DrawOverlayLine(string tag, VitalInfo vital, VitalRule rule, Vector4 color)
        {
            if (vital.Total <= 0) return;
            DrawPoolBar(vital, color, new Vector2(140, 14), $"{tag} {PctOfTotal(vital):0}%", TriggerMarker(rule, vital));
        }

        // ── Reserve-aware percentages ───────────────────────────────────
        // Thresholds are a percent of the TOTAL pool. The reserved part (top of the pool) can
        // never be reached, so every threshold is capped just below the unreserved part.

        /// <summary>Current value as a percent of the total pool (exact float, no int truncation).</summary>
        private static float PctOfTotal(VitalInfo v) => v.Total > 0 ? v.Current * 100f / v.Total : 0f;

        /// <summary>Unreserved part of the pool, in percent of the total (100 when nothing is reserved).</summary>
        private static float UnreservedPct(VitalInfo v) =>
            v.Total > 0 ? Math.Clamp(v.Unreserved * 100f / v.Total, 0f, 100f) : 100f;

        /// <summary>Highest usable threshold: 1% below the top of the unreserved part.</summary>
        private static int MaxThreshold(VitalInfo v) => Math.Clamp((int)Math.Floor(UnreservedPct(v)) - 1, 1, 99);

        /// <summary>Effective trigger percent to mark on a bar, or null if this vital presses nothing.</summary>
        private static int? TriggerMarker(VitalRule rule, VitalInfo v) =>
            rule.Enabled && rule.FlaskSlot != 0 ? Math.Min(rule.TriggerPercent, MaxThreshold(v)) : null;

        /// <summary>
        ///     Converts pre-1.3.0 thresholds (percent of the unreserved pool) to percent of the total
        ///     pool, keeping the same absolute value. Runs once per vital. Returns true if converted.
        /// </summary>
        private static bool MigrateToTotalBase(VitalRule rule, VitalInfo v)
        {
            if (rule.TotalBased || v.Total <= 0) return false;

            float factor = UnreservedPct(v) / 100f;
            int maxT = MaxThreshold(v);
            rule.TriggerPercent        = Math.Clamp((int)Math.Round(rule.TriggerPercent * factor), 1, maxT);
            rule.AutoDisconnectPercent = Math.Clamp((int)Math.Round(rule.AutoDisconnectPercent * factor), 1, maxT);
            rule.TotalBased = true;
            return true;
        }

        // ── Range-test circle (visual aid for Monster proximity's Range field) ──

        // Approximate grid-unit -> world-unit scale, borrowed from the ExplosiveRange plugin
        // (back-derived there, not independently re-verified here — good enough for a visual
        // test aid, not used for any actual trigger math).
        private const float GridToWorldScale = 10.83f;

        private void DrawMonsterRangeCircles(Entity player)
        {
            if (!_s.ShowMonsterRangeCircle) return;
            if (!player.TryGetComponent<Render>(out var render) || render == null) return;

            var world = Core.States.InGameStateObject?.CurrentWorldInstance;
            if (world == null) return;

            var win = Core.Process.WindowArea;
            float worldRadius = _s.MonsterTriggerRange * GridToWorldScale;
            DrawWorldCircle(world, render.WorldPosition, render.TerrainHeight, worldRadius,
                0xFF00FFFF, 3f, win.Width, win.Height);
        }

        private static void DrawWorldCircle(WorldData world, StdTuple3D<float> center, float terrainZ,
            float radius, uint color, float thickness, float winW, float winH)
        {
            const int N = 40;
            Span<Vector2> pts = stackalloc Vector2[N];
            for (int i = 0; i < N; i++)
            {
                float a = i * 2f * MathF.PI / N;
                pts[i] = world.WorldToScreen(new StdTuple3D<float>
                {
                    X = center.X + MathF.Cos(a) * radius,
                    Y = center.Y + MathF.Sin(a) * radius,
                    Z = terrainZ
                });
            }

            var dl = ImGui.GetBackgroundDrawList();
            for (int i = 0; i < N; i++)
                if (pts[i].X > -500 && pts[i].X < winW + 500)
                    dl.AddLine(pts[i], pts[(i + 1) % N], color, thickness);
        }

        private DiscState GetDiscState(VitalKind kind)
        {
            if (!_discState.TryGetValue(kind, out var st))
            {
                st = new DiscState();
                _discState[kind] = st;
            }
            return st;
        }

        private void FinishPendingDisconnects(string? currentAreaHash)
        {
            long now = Environment.TickCount64;
            foreach (var (kind, st) in _discState)
            {
                if (st.Attempts <= 0) continue;
                if (currentAreaHash != null && string.Equals(st.AreaHash, currentAreaHash, StringComparison.Ordinal))
                    continue;

                // Left game/area shortly after a disconnect attempt -> disarm until vital recovers (prevents reconnect loop).
                if (now - st.LastAttemptMs < 5000)
                {
                    st.Armed = false;
                    Log.Info($"Auto-disconnect [{kind}]: left game/area after {st.Attempts} attempt(s); disarmed until recovery.", Name);
                }

                st.Attempts = 0;
                st.AreaHash = "";
                st.LoggedBlocked = false;
            }
        }

        private static bool HasGracePeriod(Buffs? buffs)
        {
            if (buffs == null) return false;
            if (buffs.StatusEffects.TryGetValue("grace_period", out var eff) && eff.TimeLeft > 0f)
                return true;

            foreach (var (name, info) in buffs.StatusEffects)
            {
                if (info.TimeLeft > 0f &&
                    string.Equals(name, "grace_period", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private bool ProcessAutoDisconnect(
            VitalKind kind,
            VitalRule rule,
            VitalInfo vital,
            string? blockReason,
            string areaHash,
            string areaName)
        {
            if (!rule.Enabled || !rule.AutoDisconnect || vital.Total <= 0) return false;

            // Exact percent of the TOTAL pool as float (CurrentInPercent() truncates to int, which turned
            // low ES like 50/5694 into 0). Threshold capped below the reserved part so a value set
            // too high can't fire on a full (unreserved) pool.
            float pct = PctOfTotal(vital);
            int maxT = MaxThreshold(vital);
            int discPct = Math.Min(rule.AutoDisconnectPercent, maxT);

            var st = GetDiscState(kind);
            long now = Environment.TickCount64;

            // For Life, require Current > 0 (don't disconnect after death);
            // for ES / Ward / Mana, dropping straight to 0 while still alive MUST still trigger.
            bool inDanger = kind == VitalKind.Life
                ? vital.Current > 0 && pct <= discPct
                : pct <= discPct;

            if (inDanger)
            {
                if (!st.Armed || blockReason != null)
                {
                    if (!st.LoggedBlocked)
                    {
                        st.LoggedBlocked = true;
                        string reason = !st.Armed ? "disarmed (waiting for recovery)" : blockReason!;
                        Log.Info($"Auto-disconnect [{kind}] skipped ({reason}): {vital.Current}/{vital.Total} ({pct:0.0}% <= {discPct}%).", Name);
                    }
                    return false;
                }

                // Retry KillTCPConnectionForProcess while still in the same area & in danger, instead of
                // disarming immediately after a single call (handles multiple game sockets / transient failures).
                if (st.Attempts > 0 && (now - st.LastAttemptMs) < DisconnectRetryIntervalMs)
                {
                    return false;
                }

                if (st.Attempts >= MaxDisconnectRetries)
                {
                    st.Armed = false;
                    st.Attempts = 0;
                    st.AreaHash = "";
                    Log.Warning($"Auto-disconnect [{kind}] exhausted {MaxDisconnectRetries} retries without disconnecting ({vital.Current}/{vital.Total}, pid={Core.Process.Pid}). Ensure OriathHub is running as administrator.", Name);
                    return false;
                }

                st.Attempts++;
                st.LastAttemptMs = now;
                st.AreaHash = areaHash;
                st.LoggedBlocked = false;

                Log.Info($"Auto-disconnect [{kind}] firing (attempt {st.Attempts}/{MaxDisconnectRetries}): {vital.Current}/{vital.Total} ({pct:0.0}% <= {discPct}%), area='{areaName}', pid={Core.Process.Pid}.", Name);
                MiscHelper.KillTCPConnectionForProcess(Core.Process.Pid);
                return true;
            }

            // No longer in danger: clear stale attempt state if we recovered without disconnecting.
            if (st.Attempts > 0 && (now - st.LastAttemptMs) >= 2000)
            {
                st.Attempts = 0;
                st.AreaHash = "";
            }
            st.LoggedBlocked = false;

            int rearmPct = Math.Min(discPct + AutoDisconnectRearmBuffer, maxT);
            if (pct >= rearmPct)
            {
                if (!st.Armed)
                {
                    st.Armed = true;
                    Log.Info($"Auto-disconnect [{kind}] re-armed at {vital.Current}/{vital.Total} ({pct:0.0}% >= {rearmPct}%).", Name);
                }
                st.Attempts = 0;
                st.AreaHash = "";
            }

            return false;
        }

        private void ProcessVital(VitalKind kind, VitalRule rule, VitalInfo vital)
        {
            if (!rule.Enabled || vital.Total <= 0) return;

            // Percent of the TOTAL pool; trigger capped below the reserved part so a value set
            // too high can't fire on a full (unreserved) pool.
            float pct = PctOfTotal(vital);
            int trigPct = Math.Min(rule.TriggerPercent, MaxThreshold(vital));

            // ── Flask / Skill press ──
            int slot = rule.FlaskSlot;
            bool isFlask = slot == 1 || slot == 2;
            bool isSkill = slot == SkillSlot && (kind == VitalKind.EnergyShield || kind == VitalKind.Ward);
            if (!isFlask && !isSkill) return; // 0 = None / display-only

            VK key = slot switch
            {
                1 => _s.Flask1Key,
                2 => _s.Flask2Key,
                SkillSlot when kind == VitalKind.EnergyShield => _s.EsSkillKey,
                SkillSlot when kind == VitalKind.Ward         => _s.WardSkillKey,
                _ => VK.NONAME
            };
            if (IsKeyUnset(key)) return;

            if (pct > trigPct) return;

            if (isFlask)
            {
                // Skip if flask effect is already active.
                if (_flaskActive != null && slot - 1 < _flaskActive.Length && _flaskActive[slot - 1])
                {
                    return;
                }

                // Skip if flask has no charges.
                if (_flaskInventory != null)
                {
                    var flaskItem = _flaskInventory[0, slot - 1];
                    if (flaskItem != null && flaskItem.Address != IntPtr.Zero &&
                        flaskItem.TryGetComponent<Charges>(out var charges) && charges != null)
                    {
                        if (charges.Current < charges.PerUseCharge)
                        {
                            return;
                        }
                    }
                }
            }
            else if (isSkill)
            {
                string skillName = kind == VitalKind.EnergyShield ? _s.EsSkillName : _s.WardSkillName;
                if (!CanUseRecoverySkill(skillName))
                {
                    return;
                }
            }

            _lastUsed.TryGetValue(kind, out var last);
            var now = DateTime.Now;
            if ((now - last).TotalMilliseconds < rule.RepeatDelayMs) return;

            if (MiscHelper.KeyUp(key))
            {
                _lastUsed[kind] = now;
            }
        }

        private bool CanUseRecoverySkill(string skillName)
        {
            // No skill selected -> allow pressing the key without Actor cooldown check.
            if (string.IsNullOrWhiteSpace(skillName))
            {
                return true;
            }

            if (_actor == null) return false;
            if (!_actor.ActiveSkills.TryGetValue(skillName, out var skillInfo)) return false;
            if (!_actor.IsSkillUsable.Contains(skillName)) return false;

            if (_actor.ActiveSkillCooldowns.TryGetValue(skillInfo.UnknownIdAndEquipmentInfo, out var cd) &&
                cd.CannotBeUsed)
            {
                return false;
            }

            return true;
        }

        // ── "Surrounded" monster-proximity trigger (Murdoc's idea) ──────

        private void ProcessMonsterTrigger(MonsterTriggerRule rule, AreaInstance area, Entity player)
        {
            if (!rule.Enabled) return;

            int slot = rule.FlaskSlot;
            if (slot != 1 && slot != 2) return; // 0 = None

            VK key = slot == 1 ? _s.Flask1Key : _s.Flask2Key;
            if (IsKeyUnset(key)) return;

            int count = 0;
            foreach (var e in area.GetAwakeEntitiesSnapshot())
            {
                if (e == null || !e.IsValid) continue;
                if (e.EntityType != OriathHub.RemoteEnums.Entity.EntityTypes.Monster) continue;
                if (!e.TryGetComponent<Life>(out var mLife) || mLife == null || !mLife.IsAlive) continue;

                // Some frameworks only attach ObjectMagicProperties to Magic+ monsters (plain
                // Normal ones may not carry it at all). Missing component -> treat as Normal
                // rather than skipping the monster, so "Normal+" (i.e. count everything) works.
                Rarity monsterRarity = Rarity.Normal;
                if (e.TryGetComponent<ObjectMagicProperties>(out var omp) && omp != null)
                {
                    monsterRarity = omp.Rarity;
                }

                if (monsterRarity < rule.MinRarity) continue;
                if (player.DistanceFrom(e) > _s.MonsterTriggerRange) continue;

                count++;
                if (count >= rule.MinCount) break; // no need to keep scanning
            }

            if (count < rule.MinCount) return;

            // No cooldown timer — the only guard against spamming the key is the
            // flask's own "effect already active" / "no charges" state below.
            if (_flaskActive != null && slot - 1 < _flaskActive.Length && _flaskActive[slot - 1]) return;

            if (_flaskInventory != null)
            {
                var flaskItem = _flaskInventory[0, slot - 1];
                if (flaskItem != null && flaskItem.Address != IntPtr.Zero &&
                    flaskItem.TryGetComponent<Charges>(out var charges) && charges != null &&
                    charges.Current < charges.PerUseCharge)
                {
                    return; // not enough charges
                }
            }

            MiscHelper.KeyUp(key);
        }

        // ── Settings UI ────────────────────────────────────────────────

        public override void DrawSettings()
        {
            if (_s == null) return;

            // ── Warning ──
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.15f, 1f),
                "Auto-disconnect only works when OriathHub is run as administrator.");
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            // ── Current Vitals bars ──
            ImGui.Text("Current Vitals");
            ImGui.Spacing();

            Life? lifeComp = null;
            Actor? actorComp = null;
            var player = Core.States.GameCurrentState == GameStateTypes.InGameState
                ? Core.States.InGameStateObject?.CurrentAreaInstance?.Player
                : null;
            if (player != null && player.IsValid)
            {
                player.TryGetComponent<Life>(out lifeComp);
                player.TryGetComponent<Actor>(out actorComp);
            }

            const float barWidth = 260f;
            DrawVitalBar(lifeComp?.Health,       _s.Life,         new Vector4(0.90f, 0.20f, 0.20f, 1f), barWidth);
            DrawVitalBar(lifeComp?.Mana,         _s.Mana,         new Vector4(0.20f, 0.50f, 0.90f, 1f), barWidth);
            DrawVitalBar(lifeComp?.EnergyShield, _s.EnergyShield, new Vector4(0.30f, 0.85f, 0.85f, 1f), barWidth);
            DrawVitalBar(lifeComp?.Ward,         _s.Ward,         new Vector4(0.70f, 0.70f, 0.70f, 1f), barWidth);

            ImGui.Spacing();

            bool changed = false;

            // ── Show overlay checkbox ──
            changed |= ImGui.Checkbox("Show overlay", ref _s.ShowOverlay);
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            // ── Disconnect key (global) ──
            ImGui.Text("Disconnect key");
            ImGui.SameLine(120);
            changed |= DrawKeyButton("disckey", CaptureTarget.Disconnect, () => _s.DisconnectKey, v => _s.DisconnectKey = v);

            // ── Flask keys (Currently only 2 flask slots) ──
            ImGui.Text("Flask 1 key");
            ImGui.SameLine(120);
            changed |= DrawKeyButton("flask1key", CaptureTarget.Flask1, () => _s.Flask1Key, v => _s.Flask1Key = v);

            ImGui.Text("Flask 2 key");
            ImGui.SameLine(120);
            changed |= DrawKeyButton("flask2key", CaptureTarget.Flask2, () => _s.Flask2Key, v => _s.Flask2Key = v);

            // ── Recovery skill keys (ES / Ward) ──
            changed |= DrawSkillKeyRow(
                "ES skill key",
                "Key for an Energy Shield recovery skill (e.g. Convalescence).",
                "esskillkey",
                CaptureTarget.EsSkill,
                () => _s.EsSkillKey,
                v => _s.EsSkillKey = v,
                ref _s.EsSkillName,
                actorComp);

            changed |= DrawSkillKeyRow(
                "Ward skill key",
                "Key for a Runic Ward recovery skill (e.g. Animus Exchange).",
                "wardskillkey",
                CaptureTarget.WardSkill,
                () => _s.WardSkillKey,
                v => _s.WardSkillKey = v,
                ref _s.WardSkillName,
                actorComp);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            // ── Vitals ──
            ImGui.Text("Vitals");
            ImGui.Spacing();
            changed |= DrawVitalSection("Life",   VitalKind.Life,         _s.Life,         lifeComp?.Health,       new Vector4(0.90f, 0.20f, 0.20f, 1f));
            changed |= DrawVitalSection("Mana",   VitalKind.Mana,        _s.Mana,         lifeComp?.Mana,         new Vector4(0.20f, 0.50f, 0.90f, 1f));
            changed |= DrawVitalSection("Shield", VitalKind.EnergyShield,_s.EnergyShield,  lifeComp?.EnergyShield, new Vector4(0.30f, 0.85f, 0.85f, 1f));
            changed |= DrawVitalSection("Ward",   VitalKind.Ward,        _s.Ward,         lifeComp?.Ward,         new Vector4(0.70f, 0.70f, 0.70f, 1f));

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            changed |= DrawMonsterTriggerListSection();

            if (changed) SaveSettings();
        }

        // ── "Surrounded" monster-proximity section (supports multiple rules) ───

        private bool DrawMonsterTriggerListSection()
        {
            bool changed = false;

            ImGui.Text("Monster proximity");
            ImGui.TextDisabled("Press a flask when N+ monsters of a rarity are within range.");
            ImGui.Spacing();

            // Range applies to every condition below — set it once here.
            ImGui.Text("Range active");
            ImGui.SameLine(130);
            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderInt("##globalRange", ref _s.MonsterTriggerRange, 1, 150, "%d")) changed = true;
            if (_s.MonsterTriggerRange < 1) _s.MonsterTriggerRange = 1;

            changed |= ImGui.Checkbox("Show range circle (test)", ref _s.ShowMonsterRangeCircle);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Draws a circle around your character at this Range so you can see it in-game.\n" +
                                  "Visual only — doesn't affect the actual trigger.");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            MonsterTriggerRule? toRemove = null;

            for (var i = 0; i < _s.MonsterTriggers.Count; i++)
            {
                ImGui.PushID(i);
                changed |= DrawMonsterTriggerSection(_s.MonsterTriggers[i], out bool remove);
                if (remove) toRemove = _s.MonsterTriggers[i];
                ImGui.PopID();
            }

            if (toRemove != null)
            {
                _s.MonsterTriggers.Remove(toRemove);
                _renamingMonsterRule.Remove(toRemove);
                changed = true;
            }

            if (ImGui.Button("+ Add condition"))
            {
                _s.MonsterTriggers.Add(new MonsterTriggerRule());
                changed = true;
            }

            return changed;
        }

        private bool DrawMonsterTriggerSection(MonsterTriggerRule rule, out bool remove)
        {
            bool changed = false;
            remove = false;

            changed |= ImGui.Checkbox("##monEn", ref rule.Enabled);
            ImGui.SameLine();

            bool renaming = _renamingMonsterRule.Contains(rule);
            if (renaming)
            {
                ImGui.SetNextItemWidth(160);
                if (string.IsNullOrEmpty(rule.Name)) rule.Name = "Condition";
                if (ImGui.InputText("##monName", ref rule.Name, 40,
                        ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll))
                {
                    _renamingMonsterRule.Remove(rule);
                    changed = true;
                }

                ImGui.SameLine();
                if (ImGui.SmallButton("Done"))
                {
                    _renamingMonsterRule.Remove(rule);
                }
            }
            else
            {
                ImGui.Text(string.IsNullOrEmpty(rule.Name) ? "Condition" : rule.Name);
                ImGui.SameLine();
                if (ImGui.SmallButton("Rename"))
                {
                    _renamingMonsterRule.Add(rule);
                }
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Remove"))
            {
                remove = true;
            }

            if (!rule.Enabled)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                return changed;
            }

            ImGui.Indent(28);

            ImGui.Text("Active");
            ImGui.SameLine();

            ImGui.SetNextItemWidth(110);
            string[] flaskOptions = { "None", "Flask 1", "Flask 2" };
            int flaskIdx = rule.FlaskSlot;
            if (ImGui.Combo("##monFlask", ref flaskIdx, flaskOptions, flaskOptions.Length))
            {
                rule.FlaskSlot = flaskIdx;
                changed = true;
            }

            ImGui.SameLine();
            ImGui.Text("when");
            ImGui.SameLine();

            ImGui.SetNextItemWidth(50);
            if (ImGui.InputInt("##count", ref rule.MinCount, 0, 0)) changed = true;
            if (rule.MinCount < 1) rule.MinCount = 1;

            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            string[] rarityOptions = { "Magic", "Rare", "Unique" }; // Normal isn't meaningful here — always excluded
            int rarityIdx = (int)rule.MinRarity - 1; // enum: Normal=0,Magic=1,Rare=2,Unique=3 -> shift by 1
            if (rarityIdx < 0) rarityIdx = 0; // guard old saved configs that had Normal selected
            if (ImGui.Combo("##rarity", ref rarityIdx, rarityOptions, rarityOptions.Length))
            {
                rule.MinRarity = (Rarity)(rarityIdx + 1);
                changed = true;
            }

            ImGui.SameLine();
            ImGui.Text("+ monster's in range");

            ImGui.Unindent(28);

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            return changed;
        }

        // ── Progress bar ───────────────────────────────────────────────

        private static void DrawVitalBar(VitalInfo? vital, VitalRule rule, Vector4 color, float width = 260f)
        {
            if (vital is { } v && v.Total > 0)
            {
                DrawPoolBar(v, color, new Vector2(width, 18), $"{PctOfTotal(v):0}%", TriggerMarker(rule, v));
                return;
            }

            ImGui.ProgressBar(0f, new Vector2(width, 18), "N/A");
        }

        /// <summary>
        ///     Progress bar over the TOTAL pool: current value filled, reserved part shown as a
        ///     locked (striped) area at the right end, optional marker at the trigger threshold.
        /// </summary>
        private static void DrawPoolBar(VitalInfo v, Vector4 color, Vector2 size, string text, int? markerPct)
        {
            ImGui.PushStyleColor(ImGuiCol.PlotHistogram, color);
            ImGui.ProgressBar(PctOfTotal(v) / 100f, size, text);
            ImGui.PopStyleColor();

            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            float w = max.X - min.X;
            var dl = ImGui.GetWindowDrawList();

            float unres = UnreservedPct(v) / 100f;
            if (unres < 1f)
            {
                DrawLockedArea(dl, new Vector2(min.X + w * unres, min.Y), max);
            }

            if (markerPct is int m)
            {
                float x = min.X + w * m / 100f;
                dl.AddLine(new Vector2(x, min.Y), new Vector2(x, max.Y),
                    ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 1f)), 2f);
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    $"Current {v.Current} / Total {v.Total}\n" +
                    $"Reserved {v.ReservedTotal} ({100f - unres * 100f:0.#}%), unreserved {v.Unreserved}" +
                    (markerPct is int t ? $"\nTrigger at {t}% ({(int)Math.Round(t / 100f * v.Total)})" : ""));
            }
        }

        /// <summary>Shades a rectangle with diagonal stripes to mark a locked (reserved) area.</summary>
        private static void DrawLockedArea(ImDrawListPtr dl, Vector2 a, Vector2 b)
        {
            dl.AddRectFilled(a, b, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.08f, 0.75f)));
            dl.PushClipRect(a, b, true);
            uint stripe = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.15f));
            float h = b.Y - a.Y;
            for (float x = a.X - h; x < b.X; x += 6f)
            {
                dl.AddLine(new Vector2(x, b.Y), new Vector2(x + h, a.Y), stripe, 1f);
            }
            dl.PopClipRect();
        }

        /// <summary>
        ///     Threshold slider (1–99 % of the TOTAL pool). The part above <paramref name="maxT"/>
        ///     (the reserved part of the pool) is drawn locked and the value can't be dragged into it.
        /// </summary>
        private static bool DrawThresholdSlider(string id, ref int value, int maxT, int total, float width)
        {
            int eff = Math.Min(value, maxT);
            string fmt = total > 0 ? $"%d%% ({(int)Math.Round(eff / 100f * total)})" : "%d%%";
            if (value > maxT) fmt = $"%d%% -> capped {maxT}%%";

            ImGui.SetNextItemWidth(width);
            bool changed = ImGui.SliderInt(id, ref value, 1, 99, fmt);
            if (changed && value > maxT) value = maxT;

            if (maxT < 99)
            {
                var min = ImGui.GetItemRectMin();
                var max = ImGui.GetItemRectMax();
                float x = min.X + (max.X - min.X) * (maxT - 0.5f) / 98f;
                DrawLockedArea(ImGui.GetWindowDrawList(), new Vector2(x, min.Y), max);
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "Percent of the TOTAL pool (number in brackets = absolute value).\n" +
                    (maxT < 99
                        ? $"Striped part = reserved, locked: max usable is {maxT}%."
                        : "Nothing reserved: full range usable."));
            }

            return changed;
        }

        // ── Per-vital section ──────────────────────────────────────────

        private bool DrawVitalSection(string label, VitalKind kind, VitalRule rule, VitalInfo? vital, Vector4 dotColor)
        {
            bool changed = false;
            ImGui.PushID(label);

            // ── Header: checkbox + colored dot + label + live values ──
            changed |= ImGui.Checkbox("##en", ref rule.Enabled);
            ImGui.SameLine();

            // Colored dot
            var cursorPos = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            dl.AddCircleFilled(
                new Vector2(cursorPos.X + 6, cursorPos.Y + ImGui.GetTextLineHeight() / 2f),
                5f,
                ImGuiHelper.Color(
                    (byte)(dotColor.X * 255), (byte)(dotColor.Y * 255),
                    (byte)(dotColor.Z * 255), (byte)(dotColor.W * 255)));
            ImGui.Dummy(new Vector2(16, 0));
            ImGui.SameLine();

            if (vital is { } v && v.Total > 0)
            {
                ImGui.TextColored(dotColor, label);
                ImGui.SameLine();
                ImGui.Text($"{v.Current} / {v.Total}");
                if (v.ReservedTotal > 0)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled($"({v.ReservedTotal} reserved)");
                }
            }
            else
            {
                ImGui.TextColored(dotColor, label);
                ImGui.SameLine();
                ImGui.TextDisabled("(not available)");
            }

            // Only draw controls if enabled.
            if (rule.Enabled)
            {
                ImGui.Indent(28);

                // ── Trigger row: threshold slider + flask dropdown ──
                int total = vital is { } vt ? vt.Total : 0;
                int maxT = vital is { } vm && vm.Total > 0 ? MaxThreshold(vm) : 99;

                ImGui.Text("Trigger");
                ImGui.SameLine(90);
                changed |= DrawThresholdSlider("##trig", ref rule.TriggerPercent, maxT, total, 360);

                ImGui.SameLine();
                ImGui.SetNextItemWidth(120);
                string[] flaskOptions = kind switch
                {
                    VitalKind.EnergyShield => new[] { "None", "Flask 1", "Flask 2", "ES Skill" },
                    VitalKind.Ward         => new[] { "None", "Flask 1", "Flask 2", "Ward Skill" },
                    _                      => new[] { "None", "Flask 1", "Flask 2" }
                };
                int flaskIdx = Math.Clamp(rule.FlaskSlot, 0, flaskOptions.Length - 1);
                if (ImGui.Combo("##flask", ref flaskIdx, flaskOptions, flaskOptions.Length))
                {
                    rule.FlaskSlot = flaskIdx;
                    changed = true;
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Which flask or skill this vital triggers.\nKeys are configured once at the top (Flask 1/2, ES/Ward skill).");

                // ── Repeat delay row ──
                ImGui.Text("Delay");
                ImGui.SameLine(90);
                ImGui.SetNextItemWidth(180);
                if (ImGui.SliderInt("##delay", ref rule.RepeatDelayMs, 50, 2000, "%d ms"))
                {
                    changed = true;
                }

                if (rule.RepeatDelayMs < 50) rule.RepeatDelayMs = 50;

                // ── Auto-disconnect row ──
                ImGui.Spacing();
                ImGui.Indent(16);
                changed |= ImGui.Checkbox("Auto-disconnect", ref rule.AutoDisconnect);
                ImGui.SameLine(220);
                if (rule.AutoDisconnect)
                {
                    changed |= DrawThresholdSlider("##disc", ref rule.AutoDisconnectPercent, maxT, total, 300);
                    if (_discState.TryGetValue(kind, out var discSt) && !discSt.Armed)
                    {
                        ImGui.SameLine();
                        ImGui.TextColored(new Vector4(1f, 0.55f, 0.20f, 1f), "(disarmed)");
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip("Already fired — waiting for this vital to recover above the re-arm buffer.");
                    }
                }
                else
                {
                    // Show disabled slider
                    ImGui.BeginDisabled();
                    DrawThresholdSlider("##disc", ref rule.AutoDisconnectPercent, maxT, total, 300);
                    ImGui.EndDisabled();
                }

                ImGui.Unindent(16);
                ImGui.Unindent(28);
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.PopID();
            return changed;
        }

        /// <summary>
        ///     Draws a skill keybind row with live Actor.ActiveSkills selector and cooldown/readiness indicator.
        /// </summary>
        private bool DrawSkillKeyRow(
            string label,
            string tooltip,
            string id,
            CaptureTarget target,
            Func<VK> keyGetter,
            Action<VK> keySetter,
            ref string skillName,
            Actor? actor)
        {
            bool changed = false;
            skillName ??= "";

            ImGui.Text(label);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tooltip);

            ImGui.SameLine(120);
            changed |= DrawKeyButton(id, target, keyGetter, keySetter);

            // ── Skill availability selector (populated live from Actor.ActiveSkills) ──
            ImGui.SameLine(245);
            ImGui.SetNextItemWidth(175);
            string skillPreview = string.IsNullOrWhiteSpace(skillName) ? "Skill check: Off" : skillName;
            if (ImGui.BeginCombo($"##{id}skill", skillPreview))
            {
                if (ImGui.Selectable("(Off — no check)", string.IsNullOrWhiteSpace(skillName)))
                {
                    if (!string.IsNullOrEmpty(skillName))
                    {
                        skillName = "";
                        changed = true;
                    }
                }

                if (actor != null && actor.ActiveSkills.Count > 0)
                {
                    var names = new List<string>(actor.ActiveSkills.Count);
                    foreach (var k in actor.ActiveSkills.Keys)
                    {
                        if (!string.IsNullOrWhiteSpace(k)) names.Add(k);
                    }
                    names.Sort(StringComparer.OrdinalIgnoreCase);

                    foreach (var name in names)
                    {
                        bool selected = string.Equals(skillName, name, StringComparison.Ordinal);
                        if (ImGui.Selectable(name, selected))
                        {
                            skillName = name;
                            changed = true;
                        }
                        if (selected) ImGui.SetItemDefaultFocus();
                    }
                }
                else
                {
                    ImGui.TextDisabled("Enter game to list active skills");
                }

                ImGui.EndCombo();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(
                    "Optional: link this key to a skill from Actor.ActiveSkills.\n" +
                    "When set, AutoPot checks cooldown / remaining uses before pressing.\n" +
                    "Leave Off to press without checking.");
            }

            // ── Live skill status badge ──
            if (!string.IsNullOrWhiteSpace(skillName))
            {
                ImGui.SameLine();
                if (actor == null)
                {
                    ImGui.TextDisabled("in-game only");
                }
                else if (!actor.ActiveSkills.TryGetValue(skillName, out var skillInfo))
                {
                    ImGui.TextColored(new Vector4(1f, 0.75f, 0.20f, 1f), "not found");
                }
                else
                {
                    bool usable = actor.IsSkillUsable.Contains(skillName);
                    string statusText;
                    if (actor.ActiveSkillCooldowns.TryGetValue(skillInfo.UnknownIdAndEquipmentInfo, out var cd) &&
                        cd.MaxUses > 0)
                    {
                        if (cd.CannotBeUsed) usable = false;
                        int rem = Math.Max(0, cd.MaxUses - cd.TotalActiveCooldowns);
                        statusText = usable ? $"Ready ({rem}/{cd.MaxUses})" : $"Cooldown ({rem}/{cd.MaxUses})";
                    }
                    else
                    {
                        statusText = usable ? "Ready" : "Cooldown";
                    }

                    var statusColor = usable
                        ? new Vector4(0.35f, 0.90f, 0.45f, 1f)
                        : new Vector4(1f, 0.55f, 0.20f, 1f);
                    ImGui.TextColored(statusColor, statusText);
                }
            }

            return changed;
        }

        /// <summary>Draws a "Set key" capture button + clear "x" button for a single key binding.</summary>
        private bool DrawKeyButton(string id, CaptureTarget target, Func<VK> getter, Action<VK> setter)
        {
            bool changed = false;
            bool isCapturing = _capturing == target;
            VK current = getter();

            string label = isCapturing
                ? "press..."
                : IsKeyUnset(current) ? "Set key" : HotkeyHelper.DisplayName(current);

            if (ImGui.Button($"{label}##{id}", new Vector2(90, 0)))
            {
                _capturing = target;
            }

            if (isCapturing)
            {
                if (TryCaptureKey(out var vk))
                {
                    setter(vk); _capturing = CaptureTarget.None; changed = true;
                }
                else if (HotkeyHelper.IsPressed(VK.ESCAPE))
                {
                    _capturing = CaptureTarget.None;
                }
            }

            if (!IsKeyUnset(current))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"x##{id}clr"))
                {
                    setter(VK.NONAME);
                    changed = true;
                }
            }

            return changed;
        }

        // ── Helpers ────────────────────────────────────────────────────

        /// <summary>VK.NONAME or whatever HotkeyHelper considers unset.</summary>
        private static bool IsKeyUnset(VK key)
            => key == VK.NONAME || HotkeyHelper.IsUnset(key);

        /// <summary>Scan common key ranges + mouse buttons for a press. Returns true + the key if found.</summary>
        private static bool TryCaptureKey(out VK result)
        {
            // Mouse buttons (skip LBUTTON).
            if (HotkeyHelper.IsPressed(VK.RBUTTON))   { result = VK.RBUTTON;   return true; }
            if (HotkeyHelper.IsPressed(VK.MBUTTON))   { result = VK.MBUTTON;   return true; }
            if (HotkeyHelper.IsPressed(VK.XBUTTON1))  { result = VK.XBUTTON1;  return true; }
            if (HotkeyHelper.IsPressed(VK.XBUTTON2))  { result = VK.XBUTTON2;  return true; }

            // Keyboard
            for (var vk = VK.KEY_0; vk <= VK.KEY_9; vk++)
                if (HotkeyHelper.IsPressed(vk)) { result = vk; return true; }
            for (var vk = VK.KEY_A; vk <= VK.KEY_Z; vk++)
                if (HotkeyHelper.IsPressed(vk)) { result = vk; return true; }
            for (var vk = VK.F1; vk <= VK.F12; vk++)
                if (HotkeyHelper.IsPressed(vk)) { result = vk; return true; }
            for (var vk = VK.NUMPAD0; vk <= VK.NUMPAD9; vk++)
                if (HotkeyHelper.IsPressed(vk)) { result = vk; return true; }

            result = VK.NONAME;
            return false;
        }
    }
}
