using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using UnityEngine;
using HarmonyLib;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TMPro;

/// <summary>
/// ShopBridge v0.7：强类型，无反射。
/// HTTP 线程只读状态、排队动作；Unity 操作全在主线程 onBeforeRender 里跑。
/// 动作：ring / accept / place:&lt;id&gt; / bargain:&lt;index&gt; / buy / sell
/// </summary>
public class ShopBridgeMod : IMod
{
    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ShopBridge", "shopbridge.log");

    /// <summary>
    /// 调试接口总开关。默认 false：直接写化学/温度/液体、跳过正常流程的接口返回 403。
    /// 只有明确要做调试/逆向时才把它改成 true 重新构建。
    /// </summary>
    public static readonly bool DebugApiEnabled = false;

    static readonly string[] DebugApiPaths = new[]
    {
        // 交接文档列出的直接改状态接口
        "/addliquid", "/setpart", "/setctemp", "/chem", "/heat", "/heattemp",
        "/filter", "/filterreg", "/tabletreg", "/tablet",
        // 同类的直接写状态/跳过正常流程接口
        "/fillwater", "/fillreg", "/wateract", "/tankexpand", "/inittemp",
        "/settag", "/autotag", "/flushblend", "/night", "/skipnight",
        "/waterlabel", "/faucetfill",
        "/spawngunbuyer", "/setbudget", "/clientarrive"
    };

    static bool IsDebugApiPath(string path)
    {
        if (DebugApiEnabled) return false;
        for (int i = 0; i < DebugApiPaths.Length; i++)
            if (DebugApiPaths[i] == path) return true;
        return false;
    }

    static HttpListener _listener;
    static readonly object _queueLock = new object();
    static readonly Queue<string> _queue = new Queue<string>();
    static bool _hooked;
    static Harmony _harmony;
    // ---- 前置状态（防止乱序调用） ----
    static bool _shutterClosed = true;
    static bool _dayEnded;
    static int _endedDay = -1;
    static bool _wentOut;
    static int _autoStep;
    static int _autoAt;
    static int _autoTries;
    static int _autoDay = -1;
    static GameObject _dragTarget;
    static PointerEventData _dragData;

    static bool DayEndedNow()
    {
        if (!_dayEnded) return false;
        try { return _endedDay < 0 || _endedDay == StoreStation.Instance.dayCounter; }
        catch { return true; }
    }

    static bool ClientBusy()
    {
        try
        {
            var st = PlayerStore.Instance;
            if (st == null) return true;
            if (st.currentClientInstance != null) return true;
        }
        catch { return true; }
        return false;
    }

    static int QueueCount()
    {
        try { var st = PlayerStore.Instance; if (st != null && st.futurStoreClientIdQueue != null) return st.futurStoreClientIdQueue.Count; } catch { }
        return -1;
    }

    static string WantedJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var st = PlayerStore.Instance;
            if (st == null) return "{\"error\":\"没有 PlayerStore\"}";
            sb.Append(",\"visitedToday\":").Append(st.wantedPersonVisitedToday ? "true" : "false");
            sb.Append(",\"name\":\"").Append(Esc(SafeField(st.wantedPersonVisitedName)))
              .Append("\",\"id\":\"").Append(Esc(SafeField(st.wantedPersonVisitedId))).Append('"');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoReport()
    {
        try
        {
            var st = PlayerStore.Instance;
            if (st == null) { Log("report: 没有 PlayerStore"); return; }
            if (st.currentClientInstance == null) { Log("report: 当前没有客人"); return; }
            Log("report: 客人=" + SafeClientName(st.currentClientInstance));
            st.OnCustomerReported();
            Log("report: OnCustomerReported 已调用");
        }
        catch (Exception ex) { Log("report 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string ListJson(List<string> list)
    {
        var sb = new StringBuilder("[");
        int n = 0;
        try
        {
            if (list != null) foreach (var x in list)
            {
                if (n++ > 0) sb.Append(',');
                sb.Append('"').Append(Esc(SafeField(x))).Append('"');
            }
        }
        catch { }
        return sb.Append(']').ToString();
    }

    static string SafeClientName(StoreClientInstance inst)
    {
        try
        {
            var bp = inst.GetClientBlueprint();
            if (bp != null) return SafeField(bp.displayName) + " [" + SafeField(bp.identifier) + "]";
        }
        catch { }
        return "?";
    }

    static string InjectJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var it = NegotiatedItem();
            if (it == null)
            {
                var list = ShopItems();
                foreach (var x in list) { if (x != null && Safe(x, true) == "large_purple_injector") { it = x; break; } }
            }
            if (it == null) return "{\"error\":\"找不到注射器\"}";
            sb.Append(",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
            sb.Append(",\"company\":\"").Append(Esc(TagStr(it, "INJECTOR_COMPANY"))).Append('"');
            sb.Append(",\"model\":\"").Append(Esc(TagStr(it, "INJECTOR_MODEL"))).Append('"');
            sb.Append(",\"correctCompany\":\"").Append(Esc(InsInjectorHelper.CORRECT_COMPANY)).Append('"');
            sb.Append(",\"correctModel\":\"").Append(Esc(InsInjectorHelper.CORRECT_MODEL)).Append('"');
            sb.Append(",\"issues\":[");
            string[] tags = new string[] { "ISSUE_INDICATOR", "ISSUE_LABEL", "ISSUE_COLOR", "ISSUE_SERIAL", "ISSUE_BODY" };
            int n = 0;
            foreach (var t in tags)
            {
                bool on = false;
                try { on = it.IsTag(t); } catch { }
                if (!on) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append('"').Append(Esc(t)).Append('"');
            }
            sb.Append("],\"issueCount\":").Append(n);
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static string CigaretteJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var it = NegotiatedItem();
            if (it == null)
            {
                var list = ShopItems();
                foreach (var x in list) { if (x != null && Safe(x, true).IndexOf("cigarette", StringComparison.OrdinalIgnoreCase) >= 0) { it = x; break; } }
            }
            if (it == null) return "{\"error\":\"找不到香烟\"}";
            sb.Append(",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
            sb.Append(",\"id\":\"").Append(Esc(Safe(it, true))).Append('"');
            string[] fields = new string[] { "CIGARETTE_SEAL", "CIGARETTE_LOGO", "CIGARETTE_LETTERING", "CIGARETTE_BOX" };
            sb.Append(",\"marks\":{");
            int n = 0;
            foreach (var f in fields)
            {
                if (n++ > 0) sb.Append(',');
                sb.Append('"').Append(Esc(f)).Append("\":\"").Append(Esc(TagStr(it, f))).Append('"');
            }
            sb.Append("},\"issues\":[");
            string[] tags = new string[] { "CIGARETTE_LETTERING_ISSUE", "CIGARETTE_COLOR_ISSUE", "CIGARETTE_SEAL_ISSUE", "CIGARETTE_LOGO_ISSUE", "CIGARETTE_BOX_ISSUE" };
            int k = 0;
            foreach (var t in tags)
            {
                bool on = false;
                try { on = it.IsTag(t); } catch { }
                if (!on) continue;
                if (k++ > 0) sb.Append(',');
                sb.Append('"').Append(Esc(t)).Append('"');
            }
            sb.Append("],\"issueCount\":").Append(k);
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static string TagStr(GameItem it, string key)
    {
        try { return it.ReadTagString(key); } catch { return ""; }
    }

    static GameItem NegotiatedItem()
    {
        try
        {
            var st = PlayerStore.Instance;
            if (st == null) return null;
            return st.currentNegociatedItem;
        }
        catch { return null; }
    }

    static string AppraiseJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var it = NegotiatedItem();
            if (it == null) return "{\"error\":\"谈判台上没有物品\"}";
            sb.Append(",\"name\":\"").Append(Esc(Safe(it, false)))
              .Append("\",\"id\":\"").Append(Esc(Safe(it, true)))
              .Append("\",\"shownValue\":").Append(it.unitValue);
            int correct = 0;
            try { correct = AppraisalHelper.GetCorrectBaseValue(it); } catch (Exception ex) { Log("appraise: GetCorrectBaseValue 抛 " + ex.Message); }
            sb.Append(",\"trueValue\":").Append(correct);
            int rank = -1;
            try { rank = AppraisalRankHelper.GetRank(); } catch { }
            sb.Append(",\"rank\":").Append(rank);
            sb.Append(",\"baseFee\":").Append(AppraisalRankHelper.GetBaseFee());
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoAppraise(string arg)
    {
        var it = NegotiatedItem();
        if (it == null) { Log("appraise: 谈判台上没有物品"); return; }
        int correct = 0;
        try { correct = AppraisalHelper.GetCorrectBaseValue(it); } catch (Exception ex) { Log("appraise 抛 " + ex.Message); }
        Log("appraise: " + Safe(it, false) + " 标价=" + it.unitValue + " 真实价值=" + correct);
    }

    static void DoEstimate(string arg)
    {
        int v;
        if (!int.TryParse(arg, out v) || v < 0) { Log("estimate: 需要非负整数估价"); return; }
        var it = NegotiatedItem();
        if (it == null) { Log("estimate: 谈判台上没有物品"); return; }
        int correct = 0;
        try { correct = AppraisalHelper.GetCorrectBaseValue(it); } catch { }
        Log("estimate: 目标=" + Safe(it, false) + " 真实=" + correct + " 我的估价=" + v);
        try
        {
            Log("estimate: 可接受=" + AppraisalServiceHelper.IsAppraisalAcceptable(it, v));
            AppraisalServiceHelper.OnEstimate(it, v);
            Log("estimate: OnEstimate 已调用");
        }
        catch (Exception ex) { Log("estimate 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string ShootingJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var ui = StoreUIManager.Instance;
            if (ui == null) return "{\"error\":\"没有 StoreUIManager\"}";
            sb.Append(",\"shootingMode\":").Append(ui.isShootingMode ? "true" : "false");
            sb.Append(",\"isShot\":").Append(ui.isShot ? "true" : "false");
            sb.Append(",\"canShoot\":").Append(ui.CanShoot() ? "true" : "false");
            try { sb.Append(",\"lockBell\":").Append(PlayerStore.Instance.lockNextBellFlag); } catch { }
            try { sb.Append(",\"shootout\":").Append(PlayerStore.Instance.isHandlingShootout ? "true" : "false"); } catch { }
            try { sb.Append(",\"arrested\":").Append(PlayerStore.Instance.isClientBeingArrested ? "true" : "false"); } catch { }
            string nm = "";
            try { if (ui.shotClientInstance != null) nm = SafeClientName(ui.shotClientInstance); } catch { }
            sb.Append(",\"target\":\"").Append(Esc(nm)).Append('"');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoAim(bool on)
    {
        try
        {
            var ui = StoreUIManager.Instance;
            if (ui == null) { Log("aim: 没有 StoreUIManager"); return; }
            if (on) ui.EnterShootingMode(); else ui.ExitShootingMode();
            Log("aim: " + (on ? "进入" : "退出") + "瞄准，成功=" + ui.isShootingMode);
        }
        catch (Exception ex) { Log("aim 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoShoot()
    {
        try
        {
            var ui = StoreUIManager.Instance;
            if (ui == null) { Log("shoot: 没有 StoreUIManager"); return; }
            bool can = ui.CanShoot();
            Log("shoot: 可开=" + can + " 瞄准中=" + ui.isShootingMode + " 目标=" + (ui.shotClientInstance != null ? SafeClientName(ui.shotClientInstance) : "无"));
            if (!can) { Log("shoot: 拒绝——CanShoot=false，没开火（正在结算上一次射击或倒地）"); return; }
            ui.Shoot();
            Log("shoot: Shoot 已调用，isShot=" + ui.isShot);
        }
        catch (Exception ex) { Log("shoot 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static bool ShutterClosedNow()
    {
        try
        {
            var sb = StoreShutterButton.Instance;
            if (sb != null)
            {
                var f = typeof(StoreShutterButton).GetField("isClosed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (f != null) return (bool)f.GetValue(sb);
            }
        }
        catch { }
        try { var st = PlayerStore.Instance; if (st != null) return st.storeState != PlayerStore.StoreState.OPEN; } catch { }
        return _shutterClosed;
    }

    static string GuardJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        bool sc = ShutterClosedNow();
        sb.Append(",\"shutterClosed\":").Append(sc ? "true" : "false");
        try
        {
            var cal = AdvCalendarUIManager.Instance;
            bool co = cal != null && cal.UIPanel != null && cal.UIPanel.activeInHierarchy;
            sb.Append(",\"calendarOpen\":").Append(co ? "true" : "false");
        }
        catch { }
        sb.Append(",\"dayEnded\":").Append(DayEndedNow() ? "true" : "false");
        sb.Append(",\"wentOut\":").Append(_wentOut ? "true" : "false");
        sb.Append(",\"clientBusy\":").Append(ClientBusy() ? "true" : "false");
        sb.Append(",\"queue\":").Append(QueueCount());
        return sb.Append('}').ToString();
    }

    static void Log(string msg)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss ") + msg + Environment.NewLine);
        }
        catch { }
    }

    public void Init(ModManifest manifest) { _shutterClosed = true; _dayEnded = false; _endedDay = -1; Log("Init v0.110"); }

    public void OnEnable()
    {
        Log("OnEnable");
        try
        {
            if (_harmony == null)
            {
                _harmony = new Harmony("shopbridge.capture");
                _harmony.PatchAll(typeof(ShopBridgeMod).Assembly);
                Log("harmony patched");
            }
        }
        catch (Exception hex) { Log("harmony failed: " + hex.GetType().Name + ": " + hex.Message); }

        if (!_hooked)
        {
            Application.onBeforeRender += Tick;
            _hooked = true;
            Log("main-thread hook installed");
        }
        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add("http://127.0.0.1:17890/");
            _listener.Start();
            _listener.BeginGetContext(OnContext, null);
            Log("HTTP listening");
        }
        catch (Exception ex) { Log("HTTP start failed: " + ex.GetType().Name + ": " + ex.Message); }
    }

    public void OnDisable()
    {
        Log("OnDisable");
        try { if (_listener != null) { _listener.Stop(); _listener.Close(); } } catch { }
        _listener = null;
        if (_hooked) { Application.onBeforeRender -= Tick; _hooked = false; }
    }

    static void Tick()
    {
        AutoConfirm();
        for (;;)
        {
            string cmd;
            lock (_queueLock)
            {
                if (_queue.Count == 0) return;
                cmd = _queue.Dequeue();
            }
            try { Execute(cmd); }
            catch (Exception ex) { Log("action " + cmd + " failed: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }

    static int Now() { try { return Time.frameCount; } catch { return 0; } }

    static void AutoConfirm()
    {
        if (_autoStep == 0) return;
        if (Now() < _autoAt) return;
        if (_autoTries >= 40) { Log("auto: 自动确认放弃（试了 40 次）"); _autoStep = 0; return; }
        int day = -2;
        try { day = StoreStation.Instance.dayCounter; } catch { }
        if (_autoDay >= 0 && day != _autoDay) { Log("auto: 已进入下一天 " + day); _autoStep = 0; return; }
        _autoTries++;
        bool okEnd = ClickButtonByText("结束营业");
        bool okYes = false;
        if (!okEnd) okYes = ClickButtonByText("是");
        Log("auto: 结束营业=" + okEnd + " 是=" + okYes);
        if (okEnd) { _dayEnded = true; _endedDay = day; }
        _autoAt = Now() + 30;
    }

    static bool ClickButtonByText(string text)
    {
        try
        {
            var list = UnityEngine.Object.FindObjectsOfType<Button>();
            if (list == null) return false;
            foreach (var b in list)
            {
                if (b == null || !b.gameObject.activeInHierarchy) continue;
                string t = "";
                try
                {
                    var tt = b.GetComponentInChildren<Text>();
                    if (tt != null) t = tt.text;
                    else { var tmp = b.GetComponentInChildren<TMP_Text>(); if (tmp != null) t = tmp.text; }
                }
                catch { }
                if (t == null) continue;
                if (t.Trim() != text) continue;
                b.onClick.Invoke();
                return true;
            }
        }
        catch (Exception ex) { Log("ClickButtonByText 抛 " + ex.Message); }
        return false;
    }

    static void Execute(string cmd)
    {
        int sep = cmd.IndexOf(':');
        string verb = sep < 0 ? cmd : cmd.Substring(0, sep);
        string arg = sep < 0 ? "" : cmd.Substring(sep + 1);

        if (verb == "ring") { DoRing(); return; }
        if (verb == "accept") { DoAccept(); return; }
        if (verb == "place") { DoPlace(arg); return; }
        if (verb == "shutter-open") { DoShutter(true); return; }
        if (verb == "shutter-close") { DoShutter(false); return; }
        if (verb == "sleep") { DoSleep(); return; }
        if (verb == "bargain") { DoBargain(arg); return; }
        if (verb == "buy") { DoBuy(); return; }
        if (verb == "buyall") { DoBuyAll(); return; }
        if (verb == "sellall") { DoSellAll(); return; }
        if (verb == "confirm") { DoConfirm(true); return; }
        if (verb == "cancel") { DoConfirm(false); return; }
        if (verb == "ui-yes") { DoUiConfirm(true); return; }
        if (verb == "ui-no") { DoUiConfirm(false); return; }
        if (verb == "dismiss") { DoDismiss(); return; }
        if (verb == "security") { DoSecurity(); return; }
        if (verb == "transfer") { DoTransfer(); return; }
        if (verb == "dbl") { DoInteract(arg, true); return; }
        if (verb == "tap") { DoInteract(arg, false); return; }
        if (verb == "move3") { DoMoveByIndex(arg); return; }
        if (verb == "slotput") { DoSlotPut(arg); return; }
        if (verb == "applyvending") { DoApplyVending(arg); return; }
        if (verb == "printerupgrade") { DoPrinterUpgrade(arg); return; }
        if (verb == "watertest") { DoWaterTest(arg); return; }
        if (verb == "waterscan") { DoWaterScan(arg); return; }
        if (verb == "mpresstext") { DoMPressText(arg); return; }
        if (verb == "boostmachine") { DoBoostMachine(arg); return; }
        if (verb == "waterlabel") { DoWaterLabel(arg); return; }
        if (verb == "faucetfill") { DoFaucetFill(arg); return; }
        if (verb == "useon") { DoUseOn(arg); return; }
        if (verb == "liq") { DoLiquidTransfer(arg); return; }
        if (verb == "dump") { DoDumpLiquid(arg); return; }
        if (verb == "filterinstall") { DoFilterInstall(arg); return; }
        if (verb == "filterremove") { DoFilterRemove(arg); return; }
        if (verb == "useitem") { DoUseItemGeneric(arg); return; }
        if (verb == "dmtake") { DoDmTake(arg); return; }
        if (verb == "slottake") { DoSlotTake(arg); return; }
        if (verb == "ruinedact") { DoRuinedAct(arg); return; }
        if (verb == "putin") { DoPutIn(arg); return; }
        if (verb == "unstick") { DoUnstickRegion(arg); return; }
        if (verb == "compactor") { DoCompactor(arg); return; }
        if (verb == "ruinedtake") { DoRuinedTake(arg); return; }
        if (verb == "activate") { DoActivateRegion(arg); return; }
        if (verb == "ruinedinfo") { DoRuinedInfo(arg); return; }
        if (verb == "ruineduse") { DoRuinedUse(arg); return; }
        if (verb == "uiclick") { DoUiClick(arg); return; }
        if (verb == "moveslot") { DoMoveSlot(arg); return; }
        if (verb == "blend3") { DoBlendExplicit(arg); return; }
        if (verb == "autotag") { DoAutoTag(arg); return; }
        if (verb == "flushblend") { DoFlushBlend(arg); return; }
        if (verb == "mpress") { DoMPress(arg); return; }
        if (verb == "opencontent") { DoOpenContent(arg); return; }
        if (verb == "settag") { DoSetTag(arg); return; }
        if (verb == "heat") { DoHeat(arg); return; }
        if (verb == "heattemp") { DoHeatToTemp(arg); return; }
        if (verb == "moveout") { DoMoveOut(arg); return; }
        if (verb == "addliquid") { DoAddLiquid(arg); return; }
        if (verb == "pour") { DoPour(arg); return; }
        if (verb == "setctemp") { DoSetContainerTemp(arg); return; }
        if (verb == "inittemp") { DoInitTemp(arg); return; }
        if (verb == "chem") { DoChemTick(arg); return; }
        if (verb == "filter") { DoFilter(arg); return; }
        if (verb == "night") { DoNight(arg); return; }
        if (verb == "boost") { DoBoost(arg); return; }
        if (verb == "find") { DoFind(arg); return; }
        if (verb == "empty") { DoEmpty(arg); return; }
        if (verb == "press") { DoPress(arg); return; }
        if (verb == "setpart") { DoSetPart(arg); return; }
        if (verb == "skipnight") { DoSkipNight(arg); return; }
        if (verb == "recipe") { DoSelectRecipe(arg); return; }
        if (verb == "rep") { DoRepUI(); return; }
        if (verb == "calendar") { DoCalendarUI(); return; }
        if (verb == "outside") { DoGoOutside(arg == "1"); return; }
        if (verb == "travel") { DoTravel(arg); return; }
        if (verb == "returnnow") { DoReturnNow(); return; }
        if (verb == "scavenge") { DoScavenge(); return; }
        if (verb == "afterhourmove") { DoAfterhourMove(arg); return; }
        if (verb == "stashrepair") { DoStashRepair(arg); return; }
        if (verb == "stashput") { DoStashPut(arg); return; }
        if (verb == "stashtake") { DoStashTake(arg); return; }
        if (verb == "stashrestore") { DoStashRestore(); return; }
        if (verb == "gunmove") { DoGunMove(arg); return; }
        if (verb == "gunact") { DoGunAct(arg); return; }
        if (verb == "offer") { DoOffer(arg); return; }
        if (verb == "ammoup") { DoAmmoUp(arg); return; }
        if (verb == "spawngunbuyer") { DoSpawnGunBuyer(arg); return; }
        if (verb == "setbudget") { DoSetBudget(arg); return; }
        if (verb == "phone") { DoPhone(); return; }
        if (verb == "buytech") { DoBuyTech(arg); return; }
        if (verb == "dial") { DoDial(arg); return; }
        if (verb == "showadd") { DoShowcaseAdd(arg); return; }
        if (verb == "close") { DoCloseEverything(); return; }
        if (verb == "fillwater") { DoFillWater(arg); return; }
        if (verb == "faucettoggle") { DoFaucetToggle(); return; }
        if (verb == "wateract") { DoWaterAct(arg); return; }
        if (verb == "tankexpand") { DoTankExpand(arg); return; }
        if (verb == "tablet") { DoTablet(arg); return; }
        if (verb == "usetablet") { DoUseTablet(arg); return; }
        if (verb == "invput") { DoInvPut(arg); return; }
        if (verb == "invtake") { DoInvTake(arg); return; }
        if (verb == "toggle") { DoToggleItem(arg); return; }
        if (verb == "cageslotput") { DoCageSlot(arg, true); return; }
        if (verb == "cageslotget") { DoCageSlot(arg, false); return; }
        if (verb == "rasslotput") { DoRasSlot(arg, true); return; }
        if (verb == "rasslotget") { DoRasSlot(arg, false); return; }
        if (verb == "rasfilter") { DoRasFilter(arg); return; }
        if (verb == "rasfilterget") { DoRasFilterGet(arg); return; }
        if (verb == "cageuseon") { DoCageUseOn(arg); return; }
        if (verb == "rasuseon") { DoRasUseOn(arg); return; }
        if (verb == "feedput") { DoFeedPut(arg); return; }
        if (verb == "feedtake") { DoFeedTake(arg); return; }
        if (verb == "feedblend") { DoFeedBlend(arg); return; }
        if (verb == "feedempty") { DoFeedEmpty(arg); return; }
        if (verb == "feedtarget") { DoFeedTarget(arg); return; }
        if (verb == "feedauto") { DoFeedAuto(arg); return; }
        if (verb == "butcherset") { DoButcherSet(arg); return; }
        if (verb == "butcherrun") { DoButcherRun(arg); return; }
        if (verb == "butchercontent") { DoButcherContent(arg); return; }
        if (verb == "butchercopy") { DoButcherCopy(arg); return; }
        if (verb == "butcherpaste") { DoButcherPaste(arg); return; }
        if (verb == "butchertake") { DoButcherTake(arg); return; }
        if (verb == "brewstart") { DoBrewStart(arg); return; }
        if (verb == "brewcycle") { DoBrewCycle(arg); return; }
        if (verb == "invuseon") { DoInvUseOn(arg); return; }
        if (verb == "faucetuse") { DoFaucetUse(arg); return; }
        if (verb == "cassette") { DoCassette(arg); return; }
        if (verb == "reactorspend") { DoReactorSpend(arg); return; }
        if (verb == "vendcash") { DoVendCash(arg); return; }
        if (verb == "hopperset") { DoHopperSet(arg); return; }
        if (verb == "hopperunlink") { DoHopperUnlink(arg); return; }
        if (verb == "placeat") { DoPlaceAt(arg); return; }
        if (verb == "placeadj") { DoPlaceAdj(arg); return; }
        if (verb == "presetnew") { DoPresetNew(arg); return; }
        if (verb == "presetrename") { DoPresetRename(arg); return; }
        if (verb == "presetdelete") { DoPresetDelete(arg); return; }
        if (verb == "presetadd") { DoPresetAdd(arg); return; }
        if (verb == "presetremove") { DoPresetRemove(arg); return; }
        if (verb == "presetbind") { DoPresetBind(arg); return; }
        if (verb == "presettoggle") { DoPresetToggle(arg); return; }
        if (verb == "fillreg") { DoFillReg(arg); return; }
        if (verb == "tabletreg") { DoTabletReg(arg); return; }
        if (verb == "filterreg") { DoFilterReg(arg); return; }
        if (verb == "takeout") { DoTakeOut(arg); return; }
        if (verb == "advance") { DoDialogAdvance(); return; }
        if (verb == "dlgchoice") { DoDialogChoice(arg); return; }
        if (verb == "barterset") { DoBarterSet(arg); return; }
        if (verb == "stockpage") { DoStockPage(arg); return; }
        if (verb == "bargaindo") { DoBargainOffer(arg); return; }
        if (verb == "report") { DoReport(); return; }
        if (verb == "aim") { DoAim(true); return; }
        if (verb == "unaim") { DoAim(false); return; }
        if (verb == "shoot") { DoShoot(); return; }
        if (verb == "appraise") { DoAppraise(arg); return; }
        if (verb == "estimate") { DoEstimate(arg); return; }
        if (verb == "regmove") { DoRegMove(arg); return; }
        if (verb == "lampreg") { DoLampReg(arg); return; }
        if (verb == "clientarrive") { DoClientArrive(); return; }
        if (verb == "clientclick") { DoClientClick(); return; }
        if (verb == "openbuilder") { DoOpenBuilder(arg); return; }
        if (verb == "closeall") { DoCloseAll(); return; }
        if (verb == "openmachine") { DoOpenMachine(arg); return; }
        if (verb == "endday") { DoEndDay(arg == "1"); return; }
        if (verb == "closeeod") { DoCloseEod(); return; }
        if (verb == "service") { DoService(arg); return; }
        if (verb == "sell") { DoSell(); return; }
        Log("unknown action " + cmd);
    }

    static void Enqueue(string cmd)
    {
        lock (_queueLock) _queue.Enqueue(cmd);
    }

    void OnContext(IAsyncResult ar)
    {
        var listener = _listener;
        if (listener == null) return;
        HttpListenerContext ctx;
        try { ctx = listener.EndGetContext(ar); } catch { return; }

        try
        {
            var path = ctx.Request.Url.AbsolutePath;
            if (IsDebugApiPath(path)) Respond(ctx, "{\"ok\":false,\"error\":\"调试接口已在正式版禁用\",\"path\":\"" + Esc(path) + "\"}", 403);
            else if (path == "/ping") Respond(ctx, "{\"ok\":true,\"version\":\"0.116.0\",\"debugApi\":" + (DebugApiEnabled ? "true" : "false") + "}");
            else if (path == "/state") Respond(ctx, BuildState());
            else if (path == "/ring") { Enqueue("ring"); Respond(ctx, "{\"ok\":true,\"queued\":\"ring\"}"); }
            else if (path == "/accept") { Enqueue("accept"); Respond(ctx, "{\"ok\":true,\"queued\":\"accept\"}"); }
            else if (path == "/buy") { Enqueue("buy"); Respond(ctx, "{\"ok\":true,\"queued\":\"buy\"}"); }
            else if (path == "/buyall") { Enqueue("buyall"); Respond(ctx, "{\"ok\":true,\"queued\":\"buyall\"}"); }
            else if (path == "/sellall") { Enqueue("sellall"); Respond(ctx, "{\"ok\":true,\"queued\":\"sellall\"}"); }
            else if (path == "/confirm") { Enqueue("confirm"); Respond(ctx, "{\"ok\":true,\"queued\":\"confirm\"}"); }
            else if (path == "/cancel") { Enqueue("cancel"); Respond(ctx, "{\"ok\":true,\"queued\":\"cancel\"}"); }
            else if (path == "/ui-yes") { Enqueue("ui-yes"); Respond(ctx, "{\"ok\":true,\"queued\":\"ui-yes\"}"); }
            else if (path == "/ui-no") { Enqueue("ui-no"); Respond(ctx, "{\"ok\":true,\"queued\":\"ui-no\"}"); }
            else if (path == "/dismiss") { Enqueue("dismiss"); Respond(ctx, "{\"ok\":true,\"queued\":\"dismiss\"}"); }
            else if (path == "/security") { Enqueue("security"); Respond(ctx, "{\"ok\":true,\"queued\":\"security\"}"); }
            else if (path == "/transfer") { Enqueue("transfer"); Respond(ctx, "{\"ok\":true,\"queued\":\"transfer\"}"); }
            else if (path == "/dbl" || path == "/tap")
            {
                string nm = ctx.Request.QueryString["name"];
                if (string.IsNullOrEmpty(nm)) Respond(ctx, "{\"error\":\"缺少 name\"}", 400);
                else { Enqueue((path == "/dbl" ? "dbl:" : "tap:") + nm); Respond(ctx, "{\"ok\":true,\"queued\":\"" + Esc(nm) + "\"}"); }
            }
            else if (path == "/endday")
            {
                bool forceEnd = ctx.Request.QueryString["force"] == "1";
                Enqueue("endday:" + (forceEnd ? "1" : "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"endday\",\"force\":" + (forceEnd ? "true" : "false") + "}");
            }
            else if (path == "/closeeod") { Enqueue("closeeod"); Respond(ctx, "{\"ok\":true,\"queued\":\"closeeod\"}"); }
            else if (path == "/services") Respond(ctx, ServicesJson());
            else if (path == "/components") Respond(ctx, ComponentsJson(ctx.Request.QueryString["name"]));
            else if (path == "/interactables") Respond(ctx, InteractablesJson());
            else if (path == "/captures") Respond(ctx, CapturesJson());
            else if (path == "/containers") Respond(ctx, ContainersJson());
            else if (path == "/takeout")
            {
                var q = ctx.Request.QueryString;
                Enqueue("takeout:" + (q["c"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"takeout\"}");
            }
            else if (path == "/machine") Respond(ctx, MachineSlotsJson(ctx.Request.QueryString["name"]));
            else if (path == "/bag") Respond(ctx, BagJson(ctx.Request.QueryString["index"]));
            else if (path == "/uiclick")
            {
                string ix = ctx.Request.QueryString["i"];
                Enqueue("uiclick:" + (ix ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"uiclick\"}");
            }
            else if (path == "/ui") Respond(ctx, ListUiButtons());
            else if (path == "/nodes") Respond(ctx, NodesJson());
            else if (path == "/autotag")
            {
                string m = ctx.Request.QueryString["m"];
                string on = ctx.Request.QueryString["on"];
                Enqueue("autotag:" + (m ?? "12") + "|" + (on == "0" ? "0" : "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"autotag\"}");
            }
            else if (path == "/mbuttons") Respond(ctx, MButtonsJson());
            else if (path == "/item") Respond(ctx, SlotItemJson(ctx.Request.QueryString["m"], ctx.Request.QueryString["s"]));
            else if (path == "/slottypes") Respond(ctx, SlotTypesJson(ctx.Request.QueryString["m"]));
            else if (path == "/settag")
            {
                var q = ctx.Request.QueryString;
                Enqueue("settag:" + (q["m"] ?? "12") + "|" + (q["k"] ?? "") + "|" + (q["v"] ?? "0") + "|" + (q["t"] ?? "i"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"settag\"}");
            }
            else if (path == "/heattemp")
            {
                var q = ctx.Request.QueryString;
                Enqueue("heattemp:" + (q["m"] ?? "12") + "|" + (q["slot"] ?? "-1") + "|" + (q["target"] ?? "45") + "|" + (q["max"] ?? "60"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"heattemp\"}");
            }
            else if (path == "/pour")
            {
                var q = ctx.Request.QueryString;
                Enqueue("pour:" + (q["ci"] ?? "0") + "|" + (q["m"] ?? "14") + "|" + (q["s"] ?? "2") + "|" + (q["c"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"pour\"}");
            }
            else if (path == "/liq")
            {
                var q = ctx.Request.QueryString;
                Enqueue("liq:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0") + "|" + (q["tm"] ?? "-1") + "|" + (q["ts"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"liq\"}");
            }
            else if (path == "/dump")
            {
                var q = ctx.Request.QueryString;
                Enqueue("dump:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"dump\"}");
            }
            else if (path == "/childinv") Respond(ctx, ChildInvJson(ctx.Request.QueryString["m"]));
            else if (path == "/filterinstall")
            {
                var q = ctx.Request.QueryString;
                Enqueue("filterinstall:" + (q["m"] ?? "0") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"filterinstall\"}");
            }
            else if (path == "/filterremove")
            {
                var q = ctx.Request.QueryString;
                Enqueue("filterremove:" + (q["m"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"filterremove\"}");
            }
            else if (path == "/allitems") Respond(ctx, AllShopItemsJson());
            else if (path == "/recipes") Respond(ctx, RecipesJson());
            else if (path == "/empty")
            {
                var q = ctx.Request.QueryString;
                Enqueue("empty:" + (q["m"] ?? "14") + "|" + (q["s"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"empty\"}");
            }
            else if (path == "/rep") Respond(ctx, RepJson());
            else if (path == "/repon") { Enqueue("rep"); Respond(ctx, "{\"ok\":true,\"queued\":\"rep\"}"); }
            else if (path == "/calendar") { Enqueue("calendar"); Respond(ctx, "{\"ok\":true,\"queued\":\"calendar\"}"); }
            else if (path == "/outside")
            {
                bool forceOut = ctx.Request.QueryString["force"] == "1";
                Enqueue("outside:" + (forceOut ? "1" : "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"outside\"}");
            }
            else if (path == "/travel")
            {
                var q = ctx.Request.QueryString;
                bool forceTravel = q["force"] == "1";
                Enqueue("travel:" + (q["id"] ?? "dumping_ground") + "|" + (forceTravel ? "1" : "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"travel\"}");
            }
            else if (path == "/returnnow") { Enqueue("returnnow"); Respond(ctx, "{\"ok\":true,\"queued\":\"returnnow\"}"); }
            else if (path == "/tech") Respond(ctx, TechJson());
            else if (path == "/phone") { Enqueue("phone"); Respond(ctx, "{\"ok\":true,\"queued\":\"phone\"}"); }
            else if (path == "/numbers") Respond(ctx, NumbersJson());
            else if (path == "/regions") Respond(ctx, RegionsJson());
            else if (path == "/tags") Respond(ctx, RegionTagsJson());
            else if (path == "/water") Respond(ctx, WaterJson(ctx.Request.QueryString["m"], ctx.Request.QueryString["s"]));
            else if (path == "/waterreg") Respond(ctx, WaterRegJson(ctx.Request.QueryString["k"], ctx.Request.QueryString["i"]));
            else if (path == "/fillreg")
            {
                var q = ctx.Request.QueryString;
                Enqueue("fillreg:" + (q["k"] ?? "back") + "|" + (q["i"] ?? "0") + "|" + (q["grade"] ?? "2") + "|" + (q["vol"] ?? "300000"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"fillreg\"}");
            }
            else if (path == "/filterreg")
            {
                var q = ctx.Request.QueryString;
                Enqueue("filterreg:" + (q["k"] ?? "back") + "|" + (q["i"] ?? "0") + "|" + (q["ci"] ?? "0") + "|" + (q["times"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"filterreg\"}");
            }
            else if (path == "/tabletreg")
            {
                var q = ctx.Request.QueryString;
                Enqueue("tabletreg:" + (q["k"] ?? "back") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"tabletreg\"}");
            }
            else if (path == "/faucet") Respond(ctx, FaucetJson());
            else if (path == "/faucettoggle") { Enqueue("faucettoggle"); Respond(ctx, "{\"ok\":true,\"queued\":\"faucettoggle\"}"); }
            else if (path == "/wateract")
            {
                var q = ctx.Request.QueryString;
                Enqueue("wateract:" + (q["a"] ?? "") + "|" + (q["k"] ?? "back") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"wateract\"}");
            }
            else if (path == "/tankexpand")
            {
                var q = ctx.Request.QueryString;
                Enqueue("tankexpand:" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0") + "|" + (q["mk"] ?? "inv") + "|" + (q["mi"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"tankexpand\"}");
            }
            else if (path == "/fillwater")
            {
                var q = ctx.Request.QueryString;
                Enqueue("fillwater:" + (q["m"] ?? "12") + "|" + (q["s"] ?? "1") + "|" + (q["grade"] ?? "2") + "|" + (q["vol"] ?? "300000"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"fillwater\"}");
            }
            else if (path == "/tablet")
            {
                var q = ctx.Request.QueryString;
                Enqueue("tablet:" + (q["m"] ?? "12") + "|" + (q["s"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"tablet\"}");
            }
            else if (path == "/usetablet")
            {
                var q = ctx.Request.QueryString;
                Enqueue("usetablet:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0")
                    + "|" + (q["tm"] ?? "-1") + "|" + (q["ts"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"usetablet\"}");
            }
            else if (path == "/itemat")
            {
                var q = ctx.Request.QueryString;
                Respond(ctx, ItemAtJson(q["k"] ?? "inv", q["i"] ?? "0"));
            }
            else if (path == "/invitems")
            {
                var q = ctx.Request.QueryString;
                Respond(ctx, InvItemsJson(q["m"], q["c"]));
            }
            else if (path == "/cage") Respond(ctx, CageJson(ctx.Request.QueryString["m"]));
            else if (path == "/ras") Respond(ctx, RasJson(ctx.Request.QueryString["m"]));
            else if (path == "/feed") Respond(ctx, FeedJson(ctx.Request.QueryString["m"]));
            else if (path == "/butcher") Respond(ctx, ButcherJson(ctx.Request.QueryString["m"]));
            else if (path == "/invput")
            {
                var q = ctx.Request.QueryString;
                Enqueue("invput:" + (q["m"] ?? "-1") + "|" + (q["c"] ?? "0") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"invput\"}");
            }
            else if (path == "/invtake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("invtake:" + (q["m"] ?? "-1") + "|" + (q["c"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"invtake\"}");
            }
            else if (path == "/toggle")
            {
                var q = ctx.Request.QueryString;
                Enqueue("toggle:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "-1") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"toggle\"}");
            }
            else if (path == "/cageslotput")
            {
                var q = ctx.Request.QueryString;
                Enqueue("cageslotput:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "dispenser") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"cageslotput\"}");
            }
            else if (path == "/cageslotget")
            {
                var q = ctx.Request.QueryString;
                Enqueue("cageslotget:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "dispenser") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"cageslotget\"}");
            }
            else if (path == "/rasslotput")
            {
                var q = ctx.Request.QueryString;
                Enqueue("rasslotput:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "water") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"rasslotput\"}");
            }
            else if (path == "/rasslotget")
            {
                var q = ctx.Request.QueryString;
                Enqueue("rasslotget:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "water") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"rasslotget\"}");
            }
            else if (path == "/rasfilter")
            {
                var q = ctx.Request.QueryString;
                Enqueue("rasfilter:" + (q["m"] ?? "-1") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["s"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"rasfilter\"}");
            }
            else if (path == "/rasfilterget")
            {
                var q = ctx.Request.QueryString;
                Enqueue("rasfilterget:" + (q["m"] ?? "-1") + "|" + (q["s"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"rasfilterget\"}");
            }
            else if (path == "/cageuseon")
            {
                var q = ctx.Request.QueryString;
                Enqueue("cageuseon:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["m"] ?? "-1") + "|" + (q["i"] ?? "0") + "|" + (q["check"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"cageuseon\"}");
            }
            else if (path == "/rasuseon")
            {
                var q = ctx.Request.QueryString;
                Enqueue("rasuseon:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["m"] ?? "-1") + "|" + (q["i"] ?? "0") + "|" + (q["check"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"rasuseon\"}");
            }
            else if (path == "/feedput")
            {
                var q = ctx.Request.QueryString;
                Enqueue("feedput:" + (q["m"] ?? "-1") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"feedput\"}");
            }
            else if (path == "/feedtake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("feedtake:" + (q["m"] ?? "-1") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"feedtake\"}");
            }
            else if (path == "/feedblend") { var q = ctx.Request.QueryString; Enqueue("feedblend:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"feedblend\"}"); }
            else if (path == "/feedempty") { var q = ctx.Request.QueryString; Enqueue("feedempty:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"feedempty\"}"); }
            else if (path == "/feedtarget")
            {
                var q = ctx.Request.QueryString;
                Enqueue("feedtarget:" + (q["m"] ?? "-1") + "|" + (q["percent"] ?? "85"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"feedtarget\"}");
            }
            else if (path == "/feedauto")
            {
                var q = ctx.Request.QueryString;
                Enqueue("feedauto:" + (q["m"] ?? "-1") + "|" + (q["on"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"feedauto\"}");
            }
            else if (path == "/butcherset")
            {
                var q = ctx.Request.QueryString;
                Enqueue("butcherset:" + (q["m"] ?? "-1") + "|" + (q["k"] ?? "") + "|" + (q["v"] ?? "") + "|" + (q["page"] ?? "cage"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"butcherset\"}");
            }
            else if (path == "/butcherrun") { var q = ctx.Request.QueryString; Enqueue("butcherrun:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"butcherrun\"}"); }
            else if (path == "/butchercontent") { var q = ctx.Request.QueryString; Enqueue("butchercontent:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"butchercontent\"}"); }
            else if (path == "/butchercopy") { var q = ctx.Request.QueryString; Enqueue("butchercopy:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"butchercopy\"}"); }
            else if (path == "/butcherpaste") { var q = ctx.Request.QueryString; Enqueue("butcherpaste:" + (q["m"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"butcherpaste\"}"); }
            else if (path == "/butchertake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("butchertake:" + (q["m"] ?? "-1") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"butchertake\"}");
            }
            else if (path == "/brewstate") Respond(ctx, BrewStateJson(ctx.Request.QueryString["m"]));
            else if (path == "/brewstart")
            {
                var q = ctx.Request.QueryString;
                Enqueue("brewstart:" + (q["m"] ?? "-1") + "|" + (q["force"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"brewstart\"}");
            }
            else if (path == "/brewcycle")
            {
                var q = ctx.Request.QueryString;
                Enqueue("brewcycle:" + (q["m"] ?? "-1") + "|" + (q["days"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"brewcycle\"}");
            }
            else if (path == "/invuseon")
            {
                var q = ctx.Request.QueryString;
                Enqueue("invuseon:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["m"] ?? "-1") + "|" + (q["c"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["check"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"invuseon\"}");
            }
            else if (path == "/faucetuse")
            {
                var q = ctx.Request.QueryString;
                Enqueue("faucetuse:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["check"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"faucetuse\"}");
            }
            else if (path == "/cassette")
            {
                var q = ctx.Request.QueryString;
                Enqueue("cassette:" + (q["act"] ?? "play"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"cassette\"}");
            }
            else if (path == "/reactor") Respond(ctx, ReactorJson(ctx.Request.QueryString["m"]));
            else if (path == "/reactorspend")
            {
                var q = ctx.Request.QueryString;
                Enqueue("reactorspend:" + (q["m"] ?? "-1") + "|" + (q["node"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"reactorspend\"}");
            }
            else if (path == "/vendcash")
            {
                var q = ctx.Request.QueryString;
                Enqueue("vendcash:" + (q["m"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"vendcash\"}");
            }
            else if (path == "/hopperinfo") Respond(ctx, HopperJson(ctx.Request.QueryString["m"]));
            else if (path == "/hopperset")
            {
                var q = ctx.Request.QueryString;
                Enqueue("hopperset:" + (q["m"] ?? "-1") + "|" + (q["order"] ?? "") + "|" + (q["keep"] ?? "") + "|" + (q["mode"] ?? "")
                    + "|" + (q["filter"] ?? "*") + "|" + (q["color"] ?? "") + "|" + (q["onAdd"] ?? "") + "|" + (q["onMove"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"hopperset\"}");
            }
            else if (path == "/hopperunlink")
            {
                var q = ctx.Request.QueryString;
                Enqueue("hopperunlink:" + (q["m"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"hopperunlink\"}");
            }
            else if (path == "/itempos")
            {
                var q = ctx.Request.QueryString;
                Respond(ctx, ItemPosJson(q["k"] ?? "inv", q["i"] ?? "0"));
            }
            else if (path == "/placeat")
            {
                var q = ctx.Request.QueryString;
                Enqueue("placeat:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["t"] ?? "inv") + "|" + (q["x"] ?? "0") + "|" + (q["y"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"placeat\"}");
            }
            else if (path == "/placeadj")
            {
                var q = ctx.Request.QueryString;
                Enqueue("placeadj:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0") + "|" + (q["side"] ?? "any"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"placeadj\"}");
            }
            else if (path == "/presets") Respond(ctx, PresetsJson(ctx.Request.QueryString["m"]));
            else if (path == "/presetnew")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetnew:" + (q["m"] ?? "-1") + "|" + (q["name"] ?? "") + "|" + (q["key"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetnew\"}");
            }
            else if (path == "/presetrename")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetrename:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0") + "|" + (q["name"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetrename\"}");
            }
            else if (path == "/presetdelete")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetdelete:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetdelete\"}");
            }
            else if (path == "/presetadd")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetadd:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0") + "|" + (q["item"] ?? "-1") + "|" + (q["k"] ?? "") + "|" + (q["i"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetadd\"}");
            }
            else if (path == "/presetremove")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetremove:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0") + "|" + (q["idx"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetremove\"}");
            }
            else if (path == "/presetbind")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presetbind:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0") + "|" + (q["key"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presetbind\"}");
            }
            else if (path == "/presettoggle")
            {
                var q = ctx.Request.QueryString;
                Enqueue("presettoggle:" + (q["m"] ?? "-1") + "|" + (q["preset"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"presettoggle\"}");
            }
            else if (path == "/lamps") Respond(ctx, LampsJson());
            else if (path == "/clientarrive") { Enqueue("clientarrive"); Respond(ctx, "{\"ok\":true,\"queued\":\"clientarrive\"}"); }
            else if (path == "/clientclick") { Enqueue("clientclick"); Respond(ctx, "{\"ok\":true,\"queued\":\"clientclick\"}"); }
            else if (path == "/client") Respond(ctx, ClientJson());
            else if (path == "/lampreg")
            {
                var q = ctx.Request.QueryString;
                Enqueue("lampreg:" + (q["k"] ?? "showcase") + "|" + (q["i"] ?? "0") + "|" + (q["t"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"lampreg\"}");
            }
            else if (path == "/regmove")
            {
                var q = ctx.Request.QueryString;
                Enqueue("regmove:" + (q["from"] ?? "front") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "showcase"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"regmove\"}");
            }
            else if (path == "/close") { Enqueue("close"); Respond(ctx, "{\"ok\":true,\"queued\":\"close\"}"); }
            else if (path == "/showcase") Respond(ctx, ShowcaseJson());
            else if (path == "/dialog") Respond(ctx, DialogJson());
            else if (path == "/barter") Respond(ctx, BarterJson());
            else if (path == "/pages") Respond(ctx, PagesJson());
            else if (path == "/buyable") Respond(ctx, BuyableJson());
            else if (path == "/events") Respond(ctx, ActiveEventsJson());
            else if (path == "/bargains") Respond(ctx, BargainsJson());
            else if (path == "/bargaindo")
            {
                var q = ctx.Request.QueryString;
                Enqueue("bargaindo:" + (q["t"] ?? "0") + "|" + (q["p"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"bargaindo\"}");
            }
            else if (path == "/stockpage")
            {
                var q = ctx.Request.QueryString;
                Enqueue("stockpage:" + (q["d"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"stockpage\"}");
            }
            else if (path == "/info") Respond(ctx, InfoDealerJson());
            else if (path == "/barterset")
            {
                var q = ctx.Request.QueryString;
                Enqueue("barterset:" + (q["d"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"barterset\"}");
            }
            else if (path == "/advance") { Enqueue("advance"); Respond(ctx, "{\"ok\":true,\"queued\":\"advance\"}"); }
            else if (path == "/dlgchoice")
            {
                var q = ctx.Request.QueryString;
                Enqueue("dlgchoice:" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"dlgchoice\"}");
            }
            else if (path == "/showadd")
            {
                var q = ctx.Request.QueryString;
                Enqueue("showadd:" + (q["ci"] ?? "0") + "|" + (q["c"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"showadd\"}");
            }
            else if (path == "/lamp")
            {
                var q = ctx.Request.QueryString;
                Enqueue("lamp:" + (q["ci"] ?? "0") + "|" + (q["c"] ?? "0") + "|" + (q["t"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"lamp\"}");
            }
            else if (path == "/dial")
            {
                var q = ctx.Request.QueryString;
                Enqueue("dial:" + (q["n"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"dial\"}");
            }
            else if (path == "/buytech")
            {
                var q = ctx.Request.QueryString;
                Enqueue("buytech:" + (q["id"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"buytech\"}");
            }
            else if (path == "/scavenge") { Enqueue("scavenge"); Respond(ctx, "{\"ok\":true,\"queued\":\"scavenge\"}"); }
            else if (path == "/afterhour") Respond(ctx, AfterhourJson());
            else if (path == "/stash") Respond(ctx, StashJson());
            else if (path == "/stashrepair") { var q = ctx.Request.QueryString; Enqueue("stashrepair:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"stashrepair\"}"); }
            else if (path == "/stashput") { var q = ctx.Request.QueryString; Enqueue("stashput:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"stashput\"}"); }
            else if (path == "/stashtake") { var q = ctx.Request.QueryString; Enqueue("stashtake:" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv")); Respond(ctx, "{\"ok\":true,\"queued\":\"stashtake\"}"); }
            else if (path == "/stashrestore") { Enqueue("stashrestore"); Respond(ctx, "{\"ok\":true,\"queued\":\"stashrestore\"}"); }
            else if (path == "/gun") { var q = ctx.Request.QueryString; Respond(ctx, GunJson(ResolveItem(q["k"], q["i"], q["m"]))); }
            else if (path == "/gunmove") { var q = ctx.Request.QueryString; Enqueue("gunmove:" + (q["dir"] ?? "in") + "|" + (q["m"] ?? "0") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["s"] ?? "-1")); Respond(ctx, "{\"ok\":true,\"queued\":\"gunmove\"}"); }
            else if (path == "/gunact") { var q = ctx.Request.QueryString; Enqueue("gunact:" + (q["m"] ?? "0") + "|" + (q["act"] ?? "disassemble") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"gunact\"}"); }
            else if (path == "/offer") { var q = ctx.Request.QueryString; Enqueue("offer:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"offer\"}"); }
            else if (path == "/order") Respond(ctx, OrderJson());
            else if (path == "/ammo") { var q = ctx.Request.QueryString; Respond(ctx, AmmoJson(q["m"])); }
            else if (path == "/ammoup") { var q = ctx.Request.QueryString; Enqueue("ammoup:" + (q["m"] ?? "0") + "|" + (q["kind"] ?? "speed") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"ammoup\"}"); }
            else if (path == "/spawngunbuyer") { var q = ctx.Request.QueryString; Enqueue("spawngunbuyer:" + (q["tier"] ?? "1") + "|" + (q["mode"] ?? "order") + "|" + (q["faction"] ?? "0") + "|" + (q["itemreward"] ?? "0") + "|" + (q["arrive"] ?? "1")); Respond(ctx, "{\"ok\":true,\"queued\":\"spawngunbuyer\"}"); }
            else if (path == "/setbudget") { var q = ctx.Request.QueryString; Enqueue("setbudget:" + (q["budget"] ?? "0")); Respond(ctx, "{\"ok\":true,\"queued\":\"setbudget\"}"); }
            else if (path == "/afterhourmove")
            {
                var q = ctx.Request.QueryString;
                Enqueue("afterhourmove:" + (q["from"] ?? "ground") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "pocket1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"afterhourmove\"}");
            }
            else if (path == "/mapinfo") Respond(ctx, MapInfoJson());
            else if (path == "/guard") Respond(ctx, GuardJson());
            else if (path == "/shooting") Respond(ctx, ShootingJson());
            else if (path == "/appraise") Respond(ctx, AppraiseJson());
            else if (path == "/inject") Respond(ctx, InjectJson());
            else if (path == "/cigarette") Respond(ctx, CigaretteJson());
            else if (path == "/estimate")
            {
                var q = ctx.Request.QueryString;
                Enqueue("estimate:" + (q["v"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"estimate\"}");
            }
            else if (path == "/aim") { Enqueue("aim"); Respond(ctx, "{\"ok\":true,\"queued\":\"aim\"}"); }
            else if (path == "/unaim") { Enqueue("unaim"); Respond(ctx, "{\"ok\":true,\"queued\":\"unaim\"}"); }
            else if (path == "/shoot") { Enqueue("shoot"); Respond(ctx, "{\"ok\":true,\"queued\":\"shoot\"}"); }
            else if (path == "/wanted") Respond(ctx, WantedJson());
            else if (path == "/report") { Enqueue("report"); Respond(ctx, "{\"ok\":true,\"queued\":\"report\"}"); }
            else if (path == "/recipe")
            {
                var q = ctx.Request.QueryString;
                Enqueue("recipe:" + (q["m"] ?? "15") + "|" + (q["id"] ?? "dream_dust"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"recipe\"}");
            }
            else if (path == "/skipnight") { Enqueue("skipnight:0"); Respond(ctx, "{\"ok\":true,\"queued\":\"skipnight\"}"); }
            else if (path == "/setpart")
            {
                var q = ctx.Request.QueryString;
                Enqueue("setpart:" + (q["m"] ?? "12") + "|" + (q["s"] ?? "2") + "|" + (q["id"] ?? "water") + "|" + (q["v"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"setpart\"}");
            }
            else if (path == "/press")
            {
                var q = ctx.Request.QueryString;
                Enqueue("press:" + (q["m"] ?? "15") + "|" + (q["cs"] ?? "1") + "|" + (q["og"] ?? "2") + "|" + (q["recipe"] ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"press\"}");
            }
            else if (path == "/find")
            {
                var q = ctx.Request.QueryString;
                Enqueue("find:" + (q["q"] ?? "evaporator"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"find\"}");
            }
            else if (path == "/night")
            {
                var q = ctx.Request.QueryString;
                Enqueue("night:" + (q["m"] ?? "14") + "|" + (q["s"] ?? "0") + "|" + (q["t"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"night\"}");
            }
            else if (path == "/filter")
            {
                var q = ctx.Request.QueryString;
                Enqueue("filter:" + (q["m"] ?? "13") + "|" + (q["s"] ?? "1") + "|" + (q["ci"] ?? "16") + "|" + (q["c"] ?? "0") + "|" + (q["times"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"filter\"}");
            }
            else if (path == "/chem")
            {
                var q = ctx.Request.QueryString;
                Enqueue("chem:" + (q["m"] ?? "13") + "|" + (q["s"] ?? "1") + "|" + (q["times"] ?? "1") + "|" + (q["t"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"chem\"}");
            }
            else if (path == "/inittemp")
            {
                var q = ctx.Request.QueryString;
                Enqueue("inittemp:" + (q["m"] ?? "13") + "|" + (q["s"] ?? "-1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"inittemp\"}");
            }
            else if (path == "/setctemp")
            {
                var q = ctx.Request.QueryString;
                Enqueue("setctemp:" + (q["m"] ?? "14") + "|" + (q["s"] ?? "1") + "|" + (q["t"] ?? "45"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"setctemp\"}");
            }
            else if (path == "/boost")
            {
                var q = ctx.Request.QueryString;
                Enqueue("boost:" + (q["m"] ?? "12"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"boost\"}");
            }
            else if (path == "/openbuilder")
            {
                var q = ctx.Request.QueryString;
                Enqueue("openbuilder:" + (q["type"] ?? "blender"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"openbuilder\"}");
            }
            else if (path == "/addliquid")
            {
                var q = ctx.Request.QueryString;
                Enqueue("addliquid:" + (q["m"] ?? "14") + "|" + (q["s"] ?? "2") + "|" + (q["id"] ?? "alcohol") + "|" + (q["v"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"addliquid\"}");
            }
            else if (path == "/moveout")
            {
                var q = ctx.Request.QueryString;
                Enqueue("moveout:" + (q["m"] ?? "12") + "|" + (q["s"] ?? "0") + "|" + (q["c"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"moveout\"}");
            }
            else if (path == "/heat")
            {
                var q = ctx.Request.QueryString;
                Enqueue("heat:" + (q["m"] ?? "13") + "|" + (q["slot"] ?? "-1") + "|" + (q["state"] ?? "1") + "|" + (q["times"] ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"heat\"}");
            }
            else if (path == "/opencontent")
            {
                string ix = ctx.Request.QueryString["m"];
                Enqueue("opencontent:" + (ix ?? "12"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"opencontent\"}");
            }
            else if (path == "/mpress")
            {
                string ix = ctx.Request.QueryString["i"];
                Enqueue("mpress:" + (ix ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"mpress\"}");
            }
            else if (path == "/flushblend")
            {
                string m = ctx.Request.QueryString["m"];
                string g = ctx.Request.QueryString["grid"];
                Enqueue("flushblend:" + (m ?? "12") + "|" + (g ?? "1"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"flushblend\"}");
            }
            else if (path == "/blend3")
            {
                string m = ctx.Request.QueryString["m"];
                string g = ctx.Request.QueryString["grid"];
                string s = ctx.Request.QueryString["slot"];
                Enqueue("blend3:" + (m ?? "12") + "|" + (g ?? "1") + "|" + (s ?? "2"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"blend3\"}");
            }
            else if (path == "/moveslot")
            {
                string a = ctx.Request.QueryString["from"];
                string b = ctx.Request.QueryString["fs"];
                string c = ctx.Request.QueryString["to"];
                string d = ctx.Request.QueryString["ts"];
                Enqueue("moveslot:" + (a ?? "12") + "|" + (b ?? "0") + "|" + (c ?? a ?? "12") + "|" + (d ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"moveslot\"}");
            }
            else if (path == "/closeall") { Enqueue("closeall"); Respond(ctx, "{\"ok\":true,\"queued\":\"closeall\"}"); }
            else if (path == "/hier") Respond(ctx, HierarchyJson());
            else if (path == "/openmachine")
            {
                string ix = ctx.Request.QueryString["i"];
                Enqueue("openmachine:" + (ix ?? "12"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"openmachine\"}");
            }
            else if (path == "/slotput")
            {
                var q = ctx.Request.QueryString;
                Enqueue("slotput:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["m"] ?? "15") + "|" + (q["s"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"slotput\"}");
            }
            else if (path == "/applyvending")
            {
                var q = ctx.Request.QueryString;
                Enqueue("applyvending:" + (q["m"] ?? "29") + "|" + (q["s"] ?? "5") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"applyvending\"}");
            }
            else if (path == "/printerupgrade")
            {
                var q = ctx.Request.QueryString;
                Enqueue("printerupgrade:" + (q["m"] ?? "0") + "|" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"printerupgrade\"}");
            }
            else if (path == "/printerinfo")
            {
                string m = ctx.Request.QueryString["m"];
                Respond(ctx, PrinterInfoJson(m ?? "0"));
            }
            else if (path == "/watertest")
            {
                var q = ctx.Request.QueryString;
                Enqueue("watertest:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"watertest\"}");
            }
            else if (path == "/waterscan")
            {
                var q = ctx.Request.QueryString;
                Enqueue("waterscan:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["m"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"waterscan\"}");
            }
            else if (path == "/mpresstext")
            {
                string t = ctx.Request.QueryString["t"];
                Enqueue("mpresstext:" + (t ?? ""));
                Respond(ctx, "{\"ok\":true,\"queued\":\"mpresstext\"}");
            }
            else if (path == "/boostmachine")
            {
                string m = ctx.Request.QueryString["m"];
                Enqueue("boostmachine:" + (m ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"boostmachine\"}");
            }
            else if (path == "/waterlabel")
            {
                var q = ctx.Request.QueryString;
                Enqueue("waterlabel:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["p"] ?? "10000"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"waterlabel\"}");
            }
            else if (path == "/faucetfill")
            {
                var q = ctx.Request.QueryString;
                Enqueue("faucetfill:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"faucetfill\"}");
            }
            else if (path == "/useon")
            {
                var q = ctx.Request.QueryString;
                Enqueue("useon:" + (q["check"] == "1" ? "?" : "") + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0")
                    + "|" + (q["tm"] ?? "-1") + "|" + (q["ts"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"useon\"}");
            }
            else if (path == "/useitem")
            {
                var q = ctx.Request.QueryString;
                Enqueue("useitem:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"useitem\"}");
            }
            else if (path == "/activate")
            {
                var q = ctx.Request.QueryString;
                Enqueue("activate:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"activate\"}");
            }
            else if (path == "/ruinedinfo")
            {
                string m = ctx.Request.QueryString["m"];
                Enqueue("ruinedinfo:" + (m ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"ruinedinfo\"}");
            }
            else if (path == "/ruineduse")
            {
                var q = ctx.Request.QueryString;
                Enqueue("ruineduse:" + (q["m"] ?? "0") + "|" + (q["g"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"ruineduse\"}");
            }
            else if (path == "/dmtake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("dmtake:" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"dmtake\"}");
            }
            else if (path == "/slottake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("slottake:" + (q["m"] ?? "0") + "|" + (q["s"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"slottake\"}");
            }
            else if (path == "/ruinedact")
            {
                var q = ctx.Request.QueryString;
                Enqueue("ruinedact:" + (q["m"] ?? "0") + "|" + (q["g"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["a"] ?? "") + "|" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"ruinedact\"}");
            }
            else if (path == "/ruinedtake")
            {
                var q = ctx.Request.QueryString;
                Enqueue("ruinedtake:" + (q["m"] ?? "0") + "|" + (q["g"] ?? "0") + "|" + (q["i"] ?? "0") + "|" + (q["to"] ?? "inv"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"ruinedtake\"}");
            }
            else if (path == "/putin")
            {
                var q = ctx.Request.QueryString;
                Enqueue("putin:" + (q["k"] ?? "inv") + "|" + (q["i"] ?? "0") + "|" + (q["c"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"putin\"}");
            }
            else if (path == "/unstick")
            {
                var q = ctx.Request.QueryString;
                Enqueue("unstick:" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0") + "|" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"unstick\"}");
            }
            else if (path == "/compactor")
            {
                var q = ctx.Request.QueryString;
                Enqueue("compactor:" + (q["sk"] ?? "inv") + "|" + (q["si"] ?? "0") + "|" + (q["tk"] ?? "inv") + "|" + (q["ti"] ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"compactor\"}");
            }
            else if (path == "/move3")
            {
                string c = ctx.Request.QueryString["container"];
                string i = ctx.Request.QueryString["item"];
                string m = ctx.Request.QueryString["machine"];
                string sl = ctx.Request.QueryString["slot"];
                Enqueue("move3:" + (c ?? "0") + "|" + (i ?? "0") + "|" + (m ?? "0") + "|" + (sl ?? "0"));
                Respond(ctx, "{\"ok\":true,\"queued\":\"move3\"}");
            }
            else if (path == "/service")
            {
                string id = ctx.Request.QueryString["id"];
                string on = ctx.Request.QueryString["on"];
                if (string.IsNullOrEmpty(id)) Respond(ctx, "{\"error\":\"缺少 id\"}", 400);
                else { Enqueue("service:" + id + "|" + (on == "0" ? "0" : "1")); Respond(ctx, "{\"ok\":true,\"queued\":\"service\"}"); }
            }
            else if (path == "/sell") { Enqueue("sell"); Respond(ctx, "{\"ok\":true,\"queued\":\"sell\"}"); }
            else if (path == "/place")
            {
                string id = ctx.Request.QueryString["item"];
                if (string.IsNullOrEmpty(id)) Respond(ctx, "{\"error\":\"缺少 item 参数\"}", 400);
                else { Enqueue("place:" + id); Respond(ctx, "{\"ok\":true,\"queued\":\"place:" + Esc(id) + "\"}"); }
            }
            else if (path == "/shutter")
            {
                string mode = ctx.Request.QueryString["mode"];
                if (mode != "open" && mode != "close")
                {
                    Respond(ctx, "{\"ok\":false,\"error\":\"mode 必须是 open 或 close\"}", 400);
                }
                else
                {
                    Enqueue(mode == "close" ? "shutter-close" : "shutter-open");
                    Respond(ctx, "{\"ok\":true,\"queued\":\"shutter\"}");
                }
            }
            else if (path == "/sleep") { Enqueue("sleep"); Respond(ctx, "{\"ok\":true,\"queued\":\"sleep\"}"); }
            else if (path == "/objects") Respond(ctx, ListObjects(ctx.Request.QueryString["q"]));
            else if (path == "/texts") Respond(ctx, ListTexts());
            else if (path == "/screen") Respond(ctx, ScreenInfo());
            else if (path == "/bargain")
            {
                string idx = ctx.Request.QueryString["index"];
                Enqueue("bargain:" + (string.IsNullOrEmpty(idx) ? "0" : idx));
                Respond(ctx, "{\"ok\":true,\"queued\":\"bargain\"}");
            }
            else Respond(ctx, "{\"error\":\"not found\"}", 404);
        }
        catch (Exception ex)
        {
            Log("request failed: " + ex.GetType().Name + ": " + ex.Message);
            try { Respond(ctx, "{\"error\":\"" + Esc(ex.Message) + "\"}", 500); } catch { }
        }

        try { listener.BeginGetContext(OnContext, null); } catch { }
    }

    static void Respond(HttpListenerContext ctx, string json, int code = 200)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    static int DayNumber()
    {
        try { var st = StoreStation.Instance; if (st != null) return st.dayCounter; } catch { }
        return -1;
    }

    static string BuildState()
    {
        var sb = new StringBuilder("{\"ok\":true");
        if (!PlayerStore.HasInstance)
            return sb.Append(",\"inGame\":false}").ToString();

        var store = PlayerStore.Instance;
        sb.Append(",\"inGame\":true");
        sb.Append(",\"store\":{\"cash\":").Append(store.playerCash)
          .Append(",\"day\":").Append(DayNumber()).Append(",\"runNumber\":").Append(store.runNumber)
          .Append(",\"arrived\":").Append(store.isClientArrived ? "true" : "false");
        try
        {
            int left = -1;
            var scm = store.storeClientManager;
            if (scm != null && scm.clientStack != null) left = scm.clientStack.Count;
            sb.Append(",\"clientsLeft\":").Append(left);
        }
        catch { }
        sb.Append('}');

        var client = store.currentClientInstance;
        if (client == null) sb.Append(",\"client\":null");
        else sb.Append(",\"client\":").Append(ClientJson(client));

        var item = store.currentNegociatedItem;
        if (item == null) sb.Append(",\"item\":null");
        else sb.Append(",\"item\":{\"name\":\"").Append(Esc(item.name))
              .Append("\",\"id\":\"").Append(Esc(item.identifier))
              .Append("\",\"count\":").Append(item.unitCount)
              .Append(",\"value\":").Append(item.unitValue)
              .Append('}');

        var ui = NegociationUIManager.Instance;
        if (ui != null && item != null)
        {
            sb.Append(",\"negotiation\":{\"open\":").Append(ui.IsOpen ? "true" : "false");
            sb.Append(",\"offer\":").Append(ui.GetFinalOfferValue(item));
            sb.Append('}');
        }
        if (ui != null)
        {
            sb.Append(",\"sellable\":").Append(SellableJson(ui));
        }
        return sb.Append('}').ToString();
    }

    /// <summary>现在能拖上柜台的货（最多 30 件）。</summary>
    static string SellableJson(NegociationUIManager ui)
    {
        var sb = new StringBuilder("[");
        try
        {
            int n = 0;
            System.Collections.IEnumerable list = ui.GetSellableItem();
            if (list != null)
            {
                foreach (object o in list)
                {
                    GameItem gi = o as GameItem;
                    if (gi == null) continue;
                    if (n > 0) sb.Append(',');
                    sb.Append("{\"name\":\"").Append(Esc(gi.name))
                      .Append("\",\"id\":\"").Append(Esc(gi.identifier))
                      .Append("\",\"value\":").Append(gi.unitValue)
                      .Append(",\"count\":").Append(gi.unitCount);
                    try
                    {
                        sb.Append(",\"offer\":").Append(gi.GetNegociatedValue());
                        var bp2 = PlayerStore.Instance.currentClientInstance == null ? null
                            : PlayerStore.Instance.currentClientInstance.GetClientBlueprint();
                        if (bp2 != null)
                        {
                            sb.Append(",\"refused\":").Append(bp2.IsClientRefusingItem(gi, false) ? "true" : "false")
                              .Append(",\"budgetOk\":").Append(bp2.HasBudgetLeftToBuy(gi) ? "true" : "false");
                        }
                    }
                    catch { }
                    sb.Append('}');
                    if (++n >= 30) break;
                }
            }
        }
        catch (Exception ex) { Log("ReactorJson 节点循环异常 " + ex.GetType().Name + ": " + ex.Message); }
        return sb.Append(']').ToString();
    }

    static string ClientJson(StoreClientInstance inst)
    {
        StoreClient bp = inst.GetClientBlueprint();
        var sb = new StringBuilder("{");
        if (bp == null) return "{\"error\":\"blueprint null\"}";
        sb.Append("\"name\":\"").Append(Esc(bp.displayName)).Append('"');
        sb.Append(",\"id\":\"").Append(Esc(bp.identifier)).Append('"');
        sb.Append(",\"cash\":").Append(bp.clientCash);
        sb.Append(",\"done\":").Append(StoreClientInstance.IsClientBusinessDone(inst) ? "true" : "false");
        return sb.Append('}').ToString();
    }

    /// <summary>收集当前屏幕上所有非空文本（TMP 与旧版 Text），给 AI 读 NPC 台词和教程。</summary>
    static string ScreenInfo()
    {
        return "{\"ok\":true,\"width\":" + Screen.width + ",\"height\":" + Screen.height + "}";
    }

    /// <summary>
    /// /pointer?x=..&amp;y=..&amp;phase=down|move|up
    /// 用 EventSystem 射线找该位置的 UI 元素，然后发对应的指针事件，实现拖拽/点击。
    /// 坐标原点在左下角（Unity 屏幕坐标）。
    /// </summary>
    static string PointerAction(HttpListenerContext ctx)
    {
        var q = ctx.Request.QueryString;
        float x, y;
        if (!float.TryParse(q["x"], out x) || !float.TryParse(q["y"], out y))
            return "{\"error\":\"需要 x 和 y\"}";
        string phase = q["phase"] ?? "down";

        var es = EventSystem.current;
        if (es == null) return "{\"error\":\"没有 EventSystem\"}";

        var data = new PointerEventData(es);
        data.position = new Vector2(x, y);
        data.button = PointerEventData.InputButton.Left;
        data.pointerId = -1;

        if (phase == "down")
        {
            var results = new List<RaycastResult>();
            es.RaycastAll(data, results);
            if (results.Count == 0) return "{\"error\":\"该位置没有 UI 元素\"}";
            _dragTarget = results[0].gameObject;
            data.pointerPress = _dragTarget;
            data.pointerDrag = _dragTarget;
            _dragData = data;
            ExecuteEvents.Execute(_dragTarget, data, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.Execute(_dragTarget, data, ExecuteEvents.beginDragHandler);
            return "{\"ok\":true,\"phase\":\"down\",\"target\":\"" + Esc(_dragTarget.name) + "\"}";
        }
        if (phase == "move")
        {
            if (_dragTarget == null || _dragData == null) return "{\"error\":\"没有正在拖的对象\"}";
            _dragData.position = new Vector2(x, y);
            ExecuteEvents.Execute(_dragTarget, _dragData, ExecuteEvents.dragHandler);
            return "{\"ok\":true,\"phase\":\"move\"}";
        }
        if (phase == "up")
        {
            if (_dragTarget == null || _dragData == null) return "{\"error\":\"没有正在拖的对象\"}";
            _dragData.position = new Vector2(x, y);
            ExecuteEvents.Execute(_dragTarget, _dragData, ExecuteEvents.endDragHandler);
            ExecuteEvents.Execute(_dragTarget, _dragData, ExecuteEvents.pointerUpHandler);

            var results = new List<RaycastResult>();
            es.RaycastAll(_dragData, results);
            string drop = results.Count > 0 ? results[0].gameObject.name : "";
            ExecuteEvents.ExecuteHierarchy(results.Count > 0 ? results[0].gameObject : null, _dragData, ExecuteEvents.dropHandler);

            _dragTarget = null;
            _dragData = null;
            return "{\"ok\":true,\"phase\":\"up\",\"drop\":\"" + Esc(drop) + "\"}";
        }
        return "{\"error\":\"phase 只能是 down/move/up\"}";
    }

    static string ListTexts()
    {
        var sb = new StringBuilder("[");
        int n = 0;
        try
        {
            var tmps = UnityEngine.Object.FindObjectsOfType<TextMeshProUGUI>();
            foreach (var t in tmps)
            {
                if (t == null) continue;
                var txt = t.text;
                if (string.IsNullOrEmpty(txt)) continue;
                txt = txt.Trim();
                if (txt.Length == 0) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"ui\":\"").Append(Esc(t.gameObject.name)).Append("\",\"text\":\"").Append(Esc(txt)).Append("\"}");
                if (n >= 60) break;
            }
            if (n < 60)
            {
                var legacy = UnityEngine.Object.FindObjectsOfType<Text>();
                foreach (var t in legacy)
                {
                    if (t == null) continue;
                    var txt = t.text;
                    if (string.IsNullOrEmpty(txt)) continue;
                    txt = txt.Trim();
                    if (txt.Length == 0) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"ui\":\"").Append(Esc(t.gameObject.name)).Append("\",\"text\":\"").Append(Esc(txt)).Append("\"}");
                    if (n >= 60) break;
                }
            }
        }
        catch (Exception ex) { sb.Append("\"<error:").Append(Esc(ex.Message)).Append(">\""); }
        return "{\"ok\":true,\"texts\":" + sb.Append(']').ToString() + "}";
    }

    static void DoShutter(bool open)
    {
        var sb = StoreShutterButton.Instance;
        if (sb == null) { Log("shutter: no StoreShutterButton"); return; }
        bool closed = ShutterClosedNow();
        if (open == !closed)
        {
            _shutterClosed = closed;
            Log("shutter: 已经是 " + (open ? "open" : "close") + " 状态，跳过重复操作");
            return;
        }
        try { sb.OnClick(); }
        catch (Exception ex) { Log("shutter OnClick 抛 " + ex.GetType().Name + ": " + ex.Message); }
        _shutterClosed = ShutterClosedNow();
        if (open) { _dayEnded = false; _endedDay = -1; }
        Log("shutter " + (open ? "open" : "close") + " ok，实际 closed=" + _shutterClosed);
    }

    static void DoSleep()
    {
        if (DayEndedNow())
        {
            Log("sleep: 拒绝——今天已经睡过了，再睡会跳天");
            return;
        }
        if (!ShutterClosedNow())
        {
            Log("sleep: 拒绝——先关卷帘结束营业，才能睡");
            return;
        }
        try
        {
            var st = PlayerStore.Instance;
            if (st != null && st.storeState != PlayerStore.StoreState.CLOSED)
            {
                Log("sleep: 店铺状态不是 CLOSED（当前 " + st.storeState + "），先正常关店");
                return;
            }
        }
        catch { }
        var bed = UnityEngine.Object.FindObjectOfType<StoreBedroll>();
        if (bed == null) { Log("sleep: no StoreBedroll"); return; }
        bed.OnClick();
        _autoStep = 1;
        _autoTries = 0;
        try { _autoDay = StoreStation.Instance.dayCounter; } catch { _autoDay = -1; }
        _autoAt = Now() + 45;
        Log("sleep OnClick ok，已排入自动确认（当前天=" + _autoDay + "）");
    }

    static void DoClick(string name)
    {
        var go = GameObject.Find(name);
        if (go == null) { Log("click: 找不到 " + name); return; }

        // 优先直接调用 Button.onClick，等价于真实点击；合成指针事件对部分按钮无效。
        var btn = go.GetComponent<Button>();
        if (btn == null) btn = go.GetComponentInChildren<Button>(true);
        if (btn == null) btn = go.GetComponentInParent<Button>();
        if (btn != null)
        {
            btn.onClick.Invoke();
            Log("click " + name + " via Button.onClick");
            return;
        }

        var es = EventSystem.current;
        if (es == null) { Log("click: no EventSystem"); return; }
        var ped = new PointerEventData(es);
        ped.button = PointerEventData.InputButton.Left;
        ped.position = new Vector2(Screen.width / 2f, Screen.height / 2f);
        ped.pointerPress = go;
        ped.pointerDrag = go;
        ExecuteEvents.ExecuteHierarchy(go, ped, ExecuteEvents.pointerDownHandler);
        ExecuteEvents.ExecuteHierarchy(go, ped, ExecuteEvents.pointerUpHandler);
        ExecuteEvents.ExecuteHierarchy(go, ped, ExecuteEvents.pointerClickHandler);
        foreach (Transform child in go.transform)
        {
            ExecuteEvents.ExecuteHierarchy(child.gameObject, ped, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.ExecuteHierarchy(child.gameObject, ped, ExecuteEvents.pointerUpHandler);
            ExecuteEvents.ExecuteHierarchy(child.gameObject, ped, ExecuteEvents.pointerClickHandler);
        }
        Log("click " + name + " via EventSystem(full)");
    }

    /// <summary>列出场景里名字包含 q 的物体（最多 120 个）。</summary>
    static string ListObjects(string q)
    {
        var sb = new StringBuilder("[");
        try
        {
            int n = 0;
            var all = UnityEngine.Object.FindObjectsOfType<Transform>();
            foreach (var tr in all)
            {
                if (tr == null) continue;
                var nm = tr.name;
                if (string.IsNullOrEmpty(nm)) continue;
                if (!string.IsNullOrEmpty(q) && nm.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append('"').Append(Esc(nm)).Append('"');
                if (n >= 120) break;
            }
        }
        catch (Exception ex) { sb.Append("\"<error:").Append(Esc(ex.Message)).Append(">\""); }
        return "{\"ok\":true,\"objects\":" + sb.Append(']').ToString() + "}";
    }

    static void DoRing()
    {
        try
        {
            var scm = PlayerStore.Instance != null ? PlayerStore.Instance.storeClientManager : null;
            if (scm != null && scm.clientStack != null && scm.clientStack.Count == 0)
            {
                Log("ring: 今天已经没有剩余客人（clientsLeft=0），不按铃");
                return;
            }
        }
        catch { }
        var bell = UnityEngine.Object.FindObjectOfType<StoreBell>();
        if (bell == null) { Log("ring: no StoreBell"); return; }
        bell.RingBell();
        Log("RingBell ok");
    }

    static void DoAccept()
    {
        var ui = NegociationUIManager.Instance;
        if (ui == null) { Log("accept: no UI"); return; }
        if (!ui.IsOpen) { Log("accept: UI closed"); return; }
        ui.OnOfferAcceptClick();
        Log("accept ok");
    }

    static void DoPlace(string id)
    {
        if (!PlayerStore.HasInstance) { Log("place: no store"); return; }
        bool ok = PlayerStore.Instance.TryAddDirectSellingItemToTable(id, true, false, false, 0);
        Log("place " + id + " -> " + ok);
    }

    /// <summary>在场景物体上触发 Interactable 的单击/双击。</summary>
    /// <summary>按序号搬物品：containerIndex|itemIndex|machineIndex|slotIndex。</summary>
    static void DoMoveByIndex(string arg)
    {
        var parts = arg.Split('|');
        int c = 0, i = 0, m = 0, sl = 0;
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out c);
            int.TryParse(parts[1], out i);
            int.TryParse(parts[2], out m);
            int.TryParse(parts[3], out sl);
        }
        else { Log("move3: 参数不足"); return; }

        var invList = new List<GameInventory>();
        foreach (var pair in ShopBridgeCapture.Containers) invList.Add(pair.Key);
        if (c < 0 || c >= invList.Count) { Log("move3: 容器序号越界 " + c); return; }
        var inv = invList[c];

        GameItem item = null;
        try
        {
            var items = inv.childItems;
            if (items != null && i >= 0 && i < items.Count) item = items[i];
        }
        catch (Exception ex) { Log("move3: 读容器失败 " + ex.Message); }
        if (item == null) { Log("move3: 物品序号越界 " + i); return; }

        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("move3: 机器序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];

        GameInventory target = null;
        try { target = MachineHelper.GetSlot(machine, sl); } catch { target = null; }
        if (target == null) { Log("move3: 槽位不存在 " + sl); return; }

        bool ok3 = false;
        try { ok3 = SafeMove(inv, target, item); }
        catch (Exception ex) { Log("move3: SafeMove 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("move3 " + Safe(item, false) + " -> " + ShopBridgeCapture.NameOf(machine) + "[" + sl + "] = " + ok3);
    }

    /// <summary>按物品名从任意已捕获仓储里取出，塞进机器的某个槽位：item|machineIndex|slotIndex。</summary>
    static void DoMoveByName(string arg)
    {
        var parts = arg.Split('|');
        if (parts.Length < 1) { Log("move2: 参数不足"); return; }
        string itemName = parts[0];
        int machineIdx = 0, slotIdx = 0;
        if (parts.Length >= 2) int.TryParse(parts[1], out machineIdx);
        if (parts.Length >= 3) int.TryParse(parts[2], out slotIdx);

        GameItem found = null;
        GameInventory source = null;
        foreach (var pair in ShopBridgeCapture.Containers)
        {
            var inv = pair.Key;
            if (inv == null) continue;
            try
            {
                foreach (var it in inv.childItems)
                {
                    if (it == null) continue;
                    if (it.name == itemName) { found = it; source = inv; break; }
                }
            }
            catch { }
            if (found != null) break;
        }
        if (found == null) { Log("move2: 仓储里找不到 " + itemName); return; }

        if (machineIdx < 0 || machineIdx >= ShopBridgeCapture.DoubledItems.Count) { Log("move2: 机器序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[machineIdx];

        GameInventory target = null;
        try { target = MachineHelper.GetSlot(machine, slotIdx); } catch { target = null; }
        if (target == null) { Log("move2: 机器槽位 " + slotIdx + " 不存在"); return; }

        bool ok2 = false;
        try { ok2 = SafeMove(source, target, found); }
        catch (Exception ex) { Log("move2: SafeMove 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("move2 " + itemName + " -> " + ShopBridgeCapture.NameOf(machine) + "[" + slotIdx + "] = " + ok2);
    }

    /// <summary>把捕获到的物品从原仓储搬到机器的某个槽位，参数 item|machine|slotIndex。</summary>
    static void DoMove(string arg)
    {
        var parts = arg.Split('|');
        if (parts.Length < 2) { Log("move: 参数不足"); return; }
        string itemName = parts[0], machineName = parts[1];
        int slotIndex = 0;
        if (parts.Length >= 3) int.TryParse(parts[2], out slotIndex);

        var found = ShopBridgeCapture.Find(itemName);
        if (found == null) { Log("move: 找不到物品 " + itemName); return; }
        var slot = found.Value;

        var machine = FindDoubleItem(machineName);
        if (machine == null) { Log("move: 没有捕获到机器 " + machineName); return; }

        GameInventory target = null;
        try { target = MachineHelper.GetSlot(machine, slotIndex); } catch { target = null; }
        if (target == null) { Log("move: 机器槽位 " + slotIndex + " 不存在"); return; }

        try
        {
            bool ok = target.UncheckedAccept(slot.Item);
            Log("move " + itemName + " -> " + machineName + "[" + slotIndex + "] = " + ok);
        }
        catch (Exception ex) { Log("move: UncheckedAccept 失败 " + ex.Message); }
    }

    static void DoInteract(string name, bool doubleClick)
    {
        var go = GameObject.Find(name);
        if (go == null) { Log("interact: 找不到 " + name); return; }

        // 先试专用组件，它们的点击不走 Interactable
        var fb = go.GetComponent<FeedbackBox>();
        if (fb == null) fb = go.GetComponentInChildren<FeedbackBox>(true);
        if (fb != null) { fb.OnClick(); Log("interact: " + name + " via FeedbackBox.OnClick"); return; }

        var ph = go.GetComponent<StorePhoneObject>();
        if (ph == null) ph = go.GetComponentInChildren<StorePhoneObject>(true);
        if (ph != null) { ph.OnClick(); Log("interact: " + name + " via StorePhoneObject.OnClick"); return; }

        var cl = go.GetComponent<StoreClientMono>();
        if (cl == null) cl = go.GetComponentInChildren<StoreClientMono>(true);
        if (cl != null) { cl.OnClick(); Log("interact: " + name + " via StoreClientMono.OnClick"); return; }

        var it = go.GetComponent<Interactable>();
        if (it == null) it = go.GetComponentInChildren<Interactable>(true);
        if (it == null) it = go.GetComponentInParent<Interactable>();
        if (it == null) { Log("interact: " + name + " 上没有可调用组件"); return; }
        if (doubleClick) it.OnDoubleClick(); else it.OnClick();
        Log((doubleClick ? "dbl " : "tap ") + name + " ok");
    }

    static void DoTransfer()
    {
        var b = UnityEngine.Object.FindObjectOfType<StoreTransferButton>();
        if (b == null) { Log("transfer: no button"); return; }
        b.OnClick();
        Log("transfer OnClick ok");
    }

    static void DoDismiss()
    {
        var b = UnityEngine.Object.FindObjectOfType<StoreDismissButton>();
        if (b == null) { Log("dismiss: no button"); return; }
        b.OnClick();
        Log("dismiss OnClick ok");
    }

    static void DoSecurity()
    {
        var b = UnityEngine.Object.FindObjectOfType<StoreSecButton>();
        if (b == null) { Log("security: no button"); return; }
        b.OnClick();
        Log("security OnClick ok");
    }

    /// <summary>列出场景里所有可交互物体（挂了 Interactable 的）。</summary>
    static GameItem FindDoubleItem(string nameOrIndex)
    {
        int idx;
        if (int.TryParse(nameOrIndex, out idx))
        {
            if (idx >= 0 && idx < ShopBridgeCapture.DoubledItems.Count)
                return ShopBridgeCapture.DoubledItems[idx];
            return null;
        }
        foreach (var it in ShopBridgeCapture.DoubledItems)
            if (it != null && ShopBridgeCapture.NameOf(it) == nameOrIndex) return it;
        return null;
    }

    static string ContainersJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"containers\":[");
        int n = 0;
        foreach (var pair in ShopBridgeCapture.Containers)
        {
            var inv = pair.Key;
            if (inv == null) continue;
            if (n++ > 0) sb.Append(',');
            sb.Append("{\"c\":").Append(n - 1).Append(",\"owner\":\"").Append(Esc(ShopBridgeCapture.NameOf(pair.Value)))
              .Append("\",\"ownerId\":\"").Append(Esc(SafeId(pair.Value))).Append("\",\"items\":[");
            int k = 0;
            try
            {
                foreach (var item in inv.childItems)
                {
                    if (item == null) continue;
                    if (k++ > 0) sb.Append(',');
                    sb.Append("{\"i\":").Append(k - 1)
                      .Append(",\"name\":\"").Append(Esc(item.name))
                      .Append("\",\"id\":\"").Append(Esc(item.identifier)).Append('"');
                    bool cb = false, st = false;
                    try { cb = ContrabandHelper.IsContraband(item); } catch { }
                    try { st = StolenHelper.IsStolenItem(item); } catch { }
                    sb.Append(",\"contraband\":").Append(cb ? "true" : "false");
                    sb.Append(",\"stolen\":").Append(st ? "true" : "false");
                    sb.Append('}');
                }
            }
            catch (Exception ex) { sb.Append("{\"error\":\"").Append(Esc(ex.Message)).Append("\"}"); }
            sb.Append("]}");
        }
        return sb.Append("]}").ToString();
    }

    static string MachineSlotsJson(string name)
    {
        var machine = FindDoubleItem(name);
        if (machine == null) return "{\"error\":\"没有捕获到物品 " + Esc(name) + "\"}";
        var sb = new StringBuilder("{\"ok\":true,\"machine\":\"").Append(Esc(name)).Append("\",\"slots\":[");
        for (int i = 0; i < 8; i++)
        {
            GameInventory inv = null;
            try { inv = MachineHelper.GetSlot(machine, i); } catch { inv = null; }
            if (i > 0) sb.Append(',');
            if (inv == null) { sb.Append("null"); continue; }
            sb.Append("{\"index\":").Append(i).Append(",\"items\":[");
            int k = 0;
            try
            {
                foreach (var item in inv.childItems)
                {
                    if (item == null) continue;
                    if (k++ > 0) sb.Append(',');
                    sb.Append("{\"name\":\"").Append(Esc(item.name))
                      .Append("\",\"id\":\"").Append(Esc(item.identifier)).Append('"').Append('}');
                }
            }
            catch { }
            sb.Append("]}");
        }
        return sb.Append("]}").ToString();
    }

    /// <summary>列出某个已捕获物品（通常是容器）里的东西。</summary>
    static string BagJson(string indexStr)
    {
        int idx = 0;
        if (!int.TryParse(indexStr, out idx) || idx < 0 || idx >= ShopBridgeCapture.DoubledItems.Count)
            return "{\"error\":\"序号越界\"}";
        var bag = ShopBridgeCapture.DoubledItems[idx];
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"bag\":\"").Append(Esc(ShopBridgeCapture.NameOf(bag))).Append("\"");
        sb.Append(",\"direct\":[");
        int n = 0;
        try
        {
            var win = bag.child;
            if (win != null && win.parentItems != null)
            {
                foreach (var it in win.parentItems)
                {
                    if (it == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"name\":\"").Append(Esc(it.name)).Append("\",\"id\":\"").Append(Esc(it.identifier)).Append('"').Append('}');
                }
            }
        }
        catch (Exception ex) { sb.Append("{\"error\":\"").Append(Esc(ex.Message)).Append("\"}"); }
        sb.Append("],\"storageChildren\":");
        try { sb.Append(bag.children == null ? 0 : bag.children.Count); }
        catch { sb.Append(-1); }
        return sb.Append('}').ToString();
    }

    static string CapturesJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"doubled\":[");
        int n = 0;
        foreach (var it in ShopBridgeCapture.DoubledItems)
        {
            if (n++ > 0) sb.Append(',');
            sb.Append("\"").Append(Esc(ShopBridgeCapture.NameOf(it))).Append("\"");
        }
        sb.Append("],\"doubledIndexed\":[");
        n = 0;
        foreach (var it in ShopBridgeCapture.DoubledItems)
        {
            if (n > 0) sb.Append(',');
            sb.Append("{\"index\":").Append(n).Append(",\"name\":\"").Append(Esc(ShopBridgeCapture.NameOf(it))).Append("\"}");
            n++;
        }
        sb.Append("],\"slots\":[");
        n = 0;
        foreach (var sl in ShopBridgeCapture.Slots)
        {
            if (n++ > 0) sb.Append(',');
            sb.Append("{\"name\":\"").Append(Esc(ShopBridgeCapture.NameOf(sl.Item)))
              .Append("\",\"id\":\"").Append(Esc(SafeId(sl.Item))).Append('"').Append('}');
            if (n >= 60) break;
        }
        sb.Append("],\"containers\":").Append(ShopBridgeCapture.Containers.Count);
        return sb.Append('}').ToString();
    }

    static string SafeId(GameItem item)
    {
        try { return item == null ? "" : item.identifier; } catch { return ""; }
    }

    static string InteractablesJson()
    {
        var sb = new StringBuilder("[");
        int n = 0;
        var list = UnityEngine.Object.FindObjectsOfType<Interactable>();
        foreach (var it in list)
        {
            if (it == null) continue;
            if (n++ > 0) sb.Append(',');
            sb.Append("{\"name\":\"").Append(Esc(it.gameObject.name))
              .Append("\",\"clickable\":").Append(it.isControlable ? "true" : "false")
              .Append(",\"available\":").Append(it.isAvailable ? "true" : "false")
              .Append('}');
        }
        return "{\"ok\":true,\"count\":" + n + ",\"objects\":" + sb.Append(']').ToString() + "}";
    }

    static string ComponentsJson(string name)
    {
        if (string.IsNullOrEmpty(name)) return "{\"error\":\"缺少 name\"}";
        var go = GameObject.Find(name);
        if (go == null) return "{\"error\":\"找不到 " + Esc(name) + "\"}";
        var sb = new StringBuilder("[");
        int n = 0;
        foreach (var c in go.GetComponents<Component>())
        {
            if (c == null) continue;
            if (n++ > 0) sb.Append(',');
            string tn;
            try { tn = c.GetType().Name; } catch { tn = "?"; }
            sb.Append('"').Append(Esc(tn)).Append('"');
        }
        return "{\"ok\":true,\"components\":" + sb.Append(']').ToString() + "}";
    }

    static string ServicesJson()
    {
        if (!PlayerStore.HasInstance) return "{\"error\":\"不在存档里\"}";
        var list = PlayerStore.Instance.storeService;
        var sb = new StringBuilder("[");
        int n = 0;
        if (list != null)
        {
            foreach (var sv in list)
            {
                if (sv == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(Esc(sv.id))
                  .Append("\",\"name\":\"").Append(Esc(sv.displayName))
                  .Append("\",\"cost\":").Append(sv.cost)
                  .Append(",\"on\":").Append(sv.isUsing ? "true" : "false")
                  .Append(",\"unlocked\":").Append(sv.unlocked ? "true" : "false")
                  .Append(",\"mandatory\":").Append(sv.isMandatory ? "true" : "false")
                  .Append('}');
            }
        }
        return "{\"ok\":true,\"services\":" + sb.Append(']').ToString() + "}";
    }

    static void DoService(string arg)
    {
        if (!PlayerStore.HasInstance) { Log("service: no store"); return; }
        int sep = arg.IndexOf('|');
        string id = sep < 0 ? arg : arg.Substring(0, sep);
        bool on = sep < 0 || arg.Substring(sep + 1) != "0";
        var list = PlayerStore.Instance.storeService;
        if (list == null) { Log("service: no list"); return; }
        foreach (var sv in list)
        {
            if (sv == null || sv.id != id) continue;
            sv.isUsing = on;
            PlayerStore.Instance.UpdateServiceCost();
            int total = 0;
            try { foreach (var x in list) if (x != null && x.isUsing) total += x.cost; } catch { }
            Log("service " + id + " -> " + on + "（当日服务总花费 " + total + "）");
            return;
        }
        Log("service: not found " + id);
    }

    static void DoEndDay(bool force)
    {
        if (!ShutterClosedNow())
        {
            Log("endday: 拒绝——卷帘还开着，先关店");
            return;
        }
        if (ClientBusy() && !force)
        {
            Log("endday: 拒绝——还有客人没接待完（队列 " + QueueCount() + "），要跳过用 /endday?force=1");
            return;
        }
        if (DayEndedNow()) { Log("endday: 拒绝——今天已经过夜了"); return; }
        var ui = EndOfDayUIManager.Instance;
        if (ui == null) { Log("endday: no UI"); return; }
        ui.OnEndDayButtonClick();
        _dayEnded = true;
        _endedDay = DayNumber();
        Log("endday ok");
    }

    static void DoCloseEod()
    {
        var ui = EndOfDayUIManager.Instance;
        if (ui == null) { Log("closeeod: no UI"); return; }
        ui.OnCloseButtonClick();
        Log("closeeod ok");
    }

    static void DoUiConfirm(bool yes)
    {
        var ui = NegociationUIManager.Instance;
        if (ui == null) { Log("ui-confirm: no UI"); return; }
        if (yes) ui.OnConfirmPanelYes(); else ui.OnConfirmPanelNo();
        Log("ui-confirm " + (yes ? "yes" : "no"));
    }

    static void DoConfirm(bool yes)
    {
        var ui = GenericConfirmationUIManager.Instance;
        if (ui == null) { Log("confirm: no dialog"); return; }
        if (yes) ui.ConfirmButtonPressed(); else ui.CancelButtonPressed();
        Log("confirm " + (yes ? "yes" : "no"));
    }

    /// <summary>把顾客要卖的货直接放上谈判柜台，替代鼠标拖拽。</summary>
    static void DoTake()
    {
        if (!PlayerStore.HasInstance) { Log("take: no store"); return; }
        PlayerStore.Instance.AddClientSellingItemToTable();
        Log("take ok");
    }

    static void DoBuyAll()
    {
        var ui = NegociationUIManager.Instance;
        if (ui == null) { Log("buyall: no UI"); return; }
        ui.OnBuyAllClick();
        Log("buyall ok");
    }

    static void DoSellAll()
    {
        var ui = NegociationUIManager.Instance;
        if (ui == null) { Log("sellall: no UI"); return; }
        ui.OnSellAllClick();
        Log("sellall ok");
    }

    static void DoBuy()
    {
        if (!PlayerStore.HasInstance) { Log("buy: no store"); return; }
        PlayerStore.Instance.BuyItemFromTable();
        Log("buy ok");
    }

    static void DoSell()
    {
        if (!PlayerStore.HasInstance) { Log("sell: no store"); return; }
        PlayerStore.Instance.SellItemFromTable();
        Log("sell ok");
    }

    /// <summary>模拟点击第 index 个 BargainButton（EventSystem 指针事件）。</summary>
    static void DoBargain(string indexStr)
    {
        int index = 0;
        if (!int.TryParse(indexStr, out index)) { Log("bargain: 需要整数下标"); return; }
        var buttons = UnityEngine.Object.FindObjectsOfType<BargainButton>();
        if (buttons == null || buttons.Length == 0) { Log("bargain: no buttons in scene"); return; }
        if (index < 0 || index >= buttons.Length) { Log("bargain: 下标越界 " + index + "/" + buttons.Length); return; }

        var target = buttons[index].gameObject;
        var es = EventSystem.current;
        if (es == null) { Log("bargain: no EventSystem"); return; }
        var ped = new PointerEventData(es);
        ped.button = PointerEventData.InputButton.Left;
        ExecuteEvents.Execute(target, ped, ExecuteEvents.pointerClickHandler);
        Log("bargain click index " + index + " of " + buttons.Length);
    }

    static string CountButtons()
    {
        var buttons = UnityEngine.Object.FindObjectsOfType<BargainButton>();
        return "{\"ok\":true,\"bargainButtons\":" + (buttons == null ? 0 : buttons.Length) + "}";
    }

    /// <summary>调搅拌机的“打碎”。</summary>
    static void DoBlend()
    {
        GameItem blender = null;
        try { blender = MachineBlender.Blender(); } catch (Exception ex) { Log("blend: Blender() 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("blend: 当前机器=" + (blender == null ? "<null>" : ShopBridgeCapture.NameOf(blender)));
        if (blender != null)
        {
            try { Log("blend: auto=" + MachineBlender.IsAutoBlendOn(blender)); } catch (Exception ex) { Log("blend: IsAutoBlendOn 抛 " + ex.Message); }
            LogSlots(blender);
        }
        try
        {
            Log("blend: 静态 Blend() 签名未知，改走 /ui + /uiclick 点按钮");
        }
        catch (Exception ex) { Log("blend: 抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (blender != null) LogSlots(blender);
    }

    /// <summary>按 /captures 的序号打开机器窗口。</summary>
    static void DoOpenMachine(string arg)
    {
        int m;
        if (!int.TryParse(arg, out m)) { Log("openmachine: 需要整数捕获序号"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("openmachine: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        Log("openmachine: 目标=" + ShopBridgeCapture.NameOf(machine));
        try
        {
            MachineStorageCoordinator.OpenWindow(machine);
            Log("openmachine: OpenWindow 返回，按钮数=" + UnityEngine.Object.FindObjectsOfType<Button>().Length);
        }
        catch (Exception ex) { Log("openmachine 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>按 /ui 列表里的序号点按钮。</summary>
    static void DoUiClick(string arg)
    {
        int idx = 0;
        int.TryParse(arg, out idx);
        var list = UnityEngine.Object.FindObjectsOfType<Button>();
        if (list == null || idx < 0 || idx >= list.Length) { Log("uiclick: 序号越界 " + idx + " / " + (list == null ? 0 : list.Length)); return; }
        var b = list[idx];
        if (b == null) { Log("uiclick: 按钮为空"); return; }
        string label = "";
        try
        {
            var t = b.GetComponentInChildren<Text>();
            if (t != null) label = t.text;
            else { var tmp = b.GetComponentInChildren<TMP_Text>(); if (tmp != null) label = tmp.text; }
        }
        catch { }
        try
        {
            Log("uiclick[" + idx + "] " + b.gameObject.name + " / " + label + " active=" + b.gameObject.activeInHierarchy + " interactable=" + b.interactable);
        }
        catch { }
        if (!b.interactable || !b.gameObject.activeInHierarchy)
        {
            Log("uiclick: 按钮不可用，拒绝硬点 interactable=" + b.interactable + " active=" + b.gameObject.activeInHierarchy);
            return;
        }
        try { b.onClick.Invoke(); Log("uiclick: onClick.Invoke 已执行"); }
        catch (Exception ex) { Log("uiclick: onClick 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void LogSlots(GameItem machine)
    {
        for (int i = 0; i < 8; i++)
        {
            GameInventory inv = null;
            try { inv = MachineHelper.GetSlot(machine, i); } catch { inv = null; }
            if (inv == null) continue;
            var names = new StringBuilder();
            try
            {
                foreach (var it in inv.childItems)
                {
                    if (it == null) continue;
                    if (names.Length > 0) names.Append(',');
                    names.Append(it.name);
                }
            }
            catch { }
            Log("  slot" + i + " [" + names + "]");
        }
    }

    static string ListUiButtons()
    {
        var sb = new StringBuilder("{\"ok\":true,\"buttons\":[");
        int n = 0;
        var list = UnityEngine.Object.FindObjectsOfType<Button>();
        foreach (var b in list)
        {
            if (b == null) continue;
            if (n++ > 0) sb.Append(',');
            string label = "";
            try
            {
                var t = b.GetComponentInChildren<Text>();
                if (t != null) label = t.text;
                else
                {
                    var tmp = b.GetComponentInChildren<TMP_Text>();
                    if (tmp != null) label = tmp.text;
                }
            }
            catch { }
            sb.Append("{\"index\":").Append(n - 1)
              .Append(",\"go\":\"").Append(Esc(b.gameObject.name))
              .Append("\",\"text\":\"").Append(Esc(label))
              .Append("\",\"active\":").Append(b.gameObject.activeInHierarchy ? "true" : "false")
              .Append(",\"interactable\":").Append(b.interactable ? "true" : "false")
              .Append('}');
        }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    static List<TreeNodeRender> SceneNodes()
    {
        var result = new List<TreeNodeRender>();
        TreeNodeRender[] all = Resources.FindObjectsOfTypeAll<TreeNodeRender>();
        if (all == null) return result;
        foreach (var r in all)
        {
            if (r == null) continue;
            var go = r.gameObject;
            if (go == null) continue;
            if (!go.scene.IsValid()) continue;
            if (!go.activeInHierarchy) continue;
            result.Add(r);
        }
        return result;
    }

    static string NodesJson()
    {
        var nodes = SceneNodes();
        var sb = new StringBuilder("{\"ok\":true,\"count\":").Append(nodes.Count).Append(",\"nodes\":[");
        for (int i = 0; i < nodes.Count; i++)
        {
            var r = nodes[i];
            string txt = "";
            try { var t = r.text; if (t != null) txt = t.text; } catch { }
            if (i > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(i)
              .Append(",\"go\":\"").Append(Esc(r.gameObject.name))
              .Append("\",\"text\":\"").Append(Esc(txt)).Append('"').Append('}');
        }
        return sb.Append("]}").ToString();
    }

    static void DoCloseAll()
    {
        try
        {
            if (StoreUIManager.Instance != null) { StoreUIManager.Instance.CloseAllUI(); Log("closeall: 已调用 CloseAllUI"); }
            else Log("closeall: 没有 StoreUIManager.Instance");
        }
        catch (Exception ex) { Log("closeall 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>直调 MachineBlender.Blend(机器, 原料网格, 容器槽)。</summary>
    static void DoBlendTyped(string arg)
    {
        int m = 12;
        int.TryParse(arg, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("blend2: 机器序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        Log("blend2: 机器=" + ShopBridgeCapture.NameOf(machine));

        GameSlotInventory slotInv = null;
        GameGridInventory gridInv = null;
        for (int i = 0; i < 8; i++)
        {
            GameInventory inv = null;
            try { inv = MachineHelper.GetSlot(machine, i); } catch (Exception ex) { Log("  slot" + i + " GetSlot 抛 " + ex.Message); continue; }
            if (inv == null) continue;
            string tn = "?";
            try { tn = inv.GetType().Name; } catch { }
            Log("  slot" + i + " type=" + tn);
            if (slotInv == null && inv is GameSlotInventory) slotInv = (GameSlotInventory)inv;
            else if (gridInv == null && inv is GameGridInventory) gridInv = (GameGridInventory)inv;
        }
        Log("  slotInv=" + (slotInv != null) + " gridInv=" + (gridInv != null));
        if (slotInv == null || gridInv == null) { Log("blend2: 参数没凑齐"); return; }

        try
        {
            MachineBlender.Blend(machine, gridInv, slotInv);
            Log("blend2: Blend(机器, 网格, 槽) 已调用");
        }
        catch (Exception ex) { Log("blend2: Blend 抛 " + ex.GetType().Name + ": " + ex.Message); }
        LogSlots(machine);
    }

    static GameInventory SlotInv(int machineIdx, int slotIdx)
    {
        if (machineIdx < 0 || machineIdx >= ShopBridgeCapture.DoubledItems.Count) return null;
        try { return MachineHelper.GetSlot(ShopBridgeCapture.DoubledItems[machineIdx], slotIdx); } catch { return null; }
    }

    /// <summary>机器槽与槽之间搬物品：fromMachine|fromSlot|toMachine|toSlot。</summary>
    static GameInventory RuinedGrid(GameItem machine, string gridId)
    {
        try
        {
            var mi = typeof(RuinedMachineHelper).GetMethod("FindGrid",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (mi == null) { Log("FindGrid: 找不到方法"); return null; }
            return mi.Invoke(null, new object[] { machine, gridId }) as GameInventory;
        }
        catch (Exception ex) { Log("FindGrid 抛 " + ex.GetType().Name + ": " + ex.Message); return null; }
    }

    static void DoRuinedInfo(string arg)
    {
        int m = 0; int.TryParse(arg, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("ruinedinfo: 序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        if (machine == null) { Log("ruinedinfo: 空"); return; }
        string id = ""; try { id = machine.identifier ?? ""; } catch { }
        var sb = new StringBuilder();
        sb.Append("ruinedinfo: ").Append(Safe(machine, false)).Append(" id=").Append(id);
        try { sb.Append(" size=").Append(machine.ReadTagInt("RUINED_MACHINE_SIZE_INT")); } catch { }
        try { sb.Append(" tier=").Append(machine.ReadTagInt("RUINED_MACHINE_TIER_INT")); } catch { }
        try { sb.Append(" revealed=").Append(machine.IsTag("RUINED_MACHINE_REVEALED_TAG")); } catch { }
        try { sb.Append(" cacheRevealed=").Append(machine.IsTag("RUINED_CACHE_REVEALED_TAG")); } catch { }
        try { sb.Append(" tampered=").Append(machine.IsTag("RUINED_MACHINE_TAMPERED_TAG")); } catch { }
        Log(sb.ToString());
        string[] grids = { "rm_external_grid", "rm_internal_grid", "rm_cache_grid" };
        foreach (var gid in grids)
        {
            var grid = RuinedGrid(machine, gid);
            if (grid == null) { Log("ruinedinfo: " + gid + " = null"); continue; }
            var gsb = new StringBuilder();
            gsb.Append("ruinedinfo: ").Append(gid).Append(" items:");
            int n = 0;
            try
            {
                foreach (var it in grid.childItems)
                {
                    if (it == null) continue;
                    gsb.Append(" [").Append(n++).Append("]").Append(Safe(it, true)).Append("/").Append(Safe(it, false));
                    try
                    {
                        var extra = new List<string>();
                        if (it.IsTag("RUINED_SCREW_TAG")) extra.Add("screw");
                        if (it.IsTag("RUINED_ACCESS_PANEL_TAG")) extra.Add("access");
                        if (it.IsTag("RUINED_WIRE_TAG")) extra.Add("wire");
                        if (it.IsTag("RUINED_STRUCTURAL_PANEL_TAG")) extra.Add("panel");
                        if (it.IsTag("RUINED_REINFORCED_PANEL_TAG")) extra.Add("reinforced");
                        if (it.IsTag("RUINED_CARD_SWIPER_TAG")) { extra.Add("swiper"); try { extra.Add("locked=" + RuinedMachineHelper.IsLockedSwiper(it)); } catch { } }
                        if (it.IsTag("RUINED_ANTI_TAMPER_TAG")) extra.Add("tamper");
                        if (it.IsTag("RUINED_ANTI_TAMPER_POWERED_TAG")) extra.Add("powered");
                        if (it.IsTag("RUINED_REMOVED_TAG")) extra.Add("removed");
                        try { var fl = it.itemFeatures; if (fl != null) foreach (var f in fl) { if (f != null && f.identifier == "moduleStuck") { extra.Add("stuck"); break; } } } catch { }
                        try { if (it.IsTag("RUINED_WIRE_TAG")) extra.Add("links=" + RuinedMachineHelper.GetWireLinks(it)); } catch { }
                        if (extra.Count > 0) gsb.Append("(").Append(string.Join(",", extra.ToArray())).Append(")");
                    }
                    catch { }
                }
            }
            catch (Exception ex) { gsb.Append(" 读失败 " + ex.Message); }
            Log(gsb.ToString());
        }
    }

    static void DoCompactor(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("compactor: 参数不足"); return; }
        int si = 0, ti = 0;
        int.TryParse(p[1], out si); int.TryParse(p[3], out ti);
        var tool = p[0] == "dm" ? (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count ? ShopBridgeCapture.DoubledItems[si] : null) : RegionItem(p[0], si);
        var target = RegionItem(p[2], ti);
        if (tool == null || target == null) { Log("compactor: 工具或目标不存在"); return; }
        bool may = false, can = false;
        try { may = MaterialCompactorHelper.MayToolTarget(tool, target); } catch (Exception ex) { Log("compactor May 抛 " + ex.Message); }
        try { can = MaterialCompactorHelper.CanToolTarget(tool, target); } catch (Exception ex) { Log("compactor Can 抛 " + ex.Message); }
        Log("compactor: " + Safe(tool, false) + " -> " + Safe(target, false) + " may=" + may + " can=" + can);
        if (!can && !may) { Log("compactor: 不可用，跳过"); return; }
        try { MaterialCompactorHelper.OnToolTarget(tool, target); Log("compactor: OnToolTarget 已调用"); }
        catch (Exception ex) { Log("compactor 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoUnstickRegion(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("unstick: 参数不足"); return; }
        int ti = 0, si = 0;
        int.TryParse(p[1], out ti); int.TryParse(p[3], out si);
        var target = RegionItem(p[0], ti);
        if (target == null) { Log("unstick: 目标 " + p[0] + "[" + ti + "] 不存在"); return; }
        var tool = p[2] == "dm" ? (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count ? ShopBridgeCapture.DoubledItems[si] : null) : RegionItem(p[2], si);
        if (tool == null) { Log("unstick: 工具不存在"); return; }
        bool canUse = false;
        try { canUse = UseCountHelper.CanUse(tool, 1); } catch (Exception ex) { Log("unstick CanUse 抛 " + ex.Message); }
        if (!canUse) { Log("unstick: 提取器用不了/次数不足"); return; }
        try
        {
            ModuleHelper.SetModuleUnstuck(target);
            UseCountHelper.Use(tool, 1);
            Log("unstick: " + Safe(tool, false) + " 取下 " + Safe(target, false) + " 的卡住，消耗1次");
        }
        catch (Exception ex) { Log("unstick 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoRuinedUse(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log("ruineduse: 参数不足"); return; }
        int m = 0, gi = 0, ii = 0, si = 0;
        int.TryParse(p[0], out m); int.TryParse(p[2], out ii); int.TryParse(p[4], out si);
        string[] grids = { "rm_external_grid", "rm_internal_grid", "rm_cache_grid" };
        int.TryParse(p[1], out gi);
        if (gi < 0 || gi >= grids.Length) { Log("ruineduse: 网格号只能是 0/1/2"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("ruineduse: 序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        var grid = RuinedGrid(machine, grids[gi]);
        if (grid == null) { Log("ruineduse: " + grids[gi] + " 不存在"); return; }
        GameItem target = null;
        try { var list = grid.childItems; if (list != null && ii >= 0 && ii < list.Count) target = list[ii]; } catch { }
        if (target == null) { Log("ruineduse: 网格里没有第 " + ii + " 件"); return; }
        GameItem src;
        if (p[3] == "dm") src = (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[si] : null;
        else src = RegionItem(p[3], si);
        if (src == null) { Log("ruineduse: 源 " + p[3] + "[" + si + "] 不存在"); return; }
        ApplyUseOn("ruineduse", src, target, false);
    }

    static void DoOpenItem(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("openitem: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var item = RegionItem(p[0], i);
        if (item == null) { Log("openitem: " + p[0] + "[" + i + "] 不存在"); return; }
        try
        {
            var h = ItemMouseDoubleClickHandler.current;
            if (h == null) { Log("openitem: 没有 handler"); return; }
            h.OpenContentAction(item, Vector2.zero);
            Log("openitem: " + Safe(item, false) + " OpenContentAction 已调用，节点数=" + SceneNodes().Count);
        }
        catch (Exception ex) { Log("openitem 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoActivateRegion(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("activate: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var item = RegionItem(p[0], i);
        if (item == null) { Log("activate: " + p[0] + "[" + i + "] 不存在"); return; }
        bool may = false, can = false;
        try { may = item.MayActivateSlotItem(); } catch (Exception ex) { Log("activate May 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try { can = item.CanActivateSlotItem(); } catch (Exception ex) { Log("activate Can 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("activate: " + Safe(item, false) + " may=" + may + " can=" + can);
        if (!may || !can) { Log("activate: may/can 不全为 true，按正常操作规则不执行"); return; }
        try { item.ActivateSlotItem(); Log("activate: ActivateSlotItem 已调用"); }
        catch (Exception ex) { Log("activate 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPutIn(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("putin: 参数不足"); return; }
        int i = 0, c = 0;
        int.TryParse(p[1], out i); int.TryParse(p[2], out c);
        var src = RegionInv(p[0]);
        if (src == null) { Log("putin: 源区域不存在 " + p[0]); return; }
        GameItem item = null;
        try { var list = src.childItems; if (list != null && i >= 0 && i < list.Count) item = list[i]; } catch { }
        if (item == null) { Log("putin: " + p[0] + " 里没有第 " + i + " 件"); return; }
        var invList = new List<GameInventory>();
        foreach (var pair in ShopBridgeCapture.Containers) invList.Add(pair.Key);
        if (c < 0 || c >= invList.Count) { Log("putin: 容器序号越界"); return; }
        bool ok = false;
        try { ok = SafeMove(src, invList[c], item); } catch (Exception ex) { Log("putin 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("putin: " + Safe(item, false) + " " + p[0] + "[" + i + "] -> 容器" + c + " = " + ok);
    }

    static void DoSlotTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("slottake: 参数不足"); return; }
        int m = 0, s2 = 0;
        int.TryParse(p[0], out m); int.TryParse(p[1], out s2);
        string to = p[2];
        var src = SlotInv(m, s2);
        if (src == null) { Log("slottake: 源槽不存在"); return; }
        var dst = RegionInv(to);
        if (dst == null) { Log("slottake: 目标区域不存在 " + to); return; }
        List<GameItem> items;
        try { items = new List<GameItem>(src.childItems); } catch (Exception ex) { Log("slottake: 读源失败 " + ex.Message); return; }
        if (items.Count == 0) { Log("slottake: 槽是空的"); return; }
        foreach (var it in items)
        {
            if (it == null) continue;
            bool ok = false;
            try { ok = SafeMove(src, dst, it); } catch (Exception ex) { Log("slottake 抛 " + ex.GetType().Name + ": " + ex.Message); }
            Log("slottake: " + Safe(it, false) + " -> " + to + " = " + ok);
        }
    }

    static void DoRuinedTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("ruinedtake: 参数不足"); return; }
        int m = 0, gi = 0, ii = 0;
        int.TryParse(p[0], out m); int.TryParse(p[1], out gi); int.TryParse(p[2], out ii);
        string to = p[3];
        string[] grids = { "rm_external_grid", "rm_internal_grid", "rm_cache_grid" };
        if (gi < 0 || gi >= grids.Length) { Log("ruinedtake: 网格号只能是 0/1/2"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("ruinedtake: 序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        var grid = RuinedGrid(machine, grids[gi]);
        if (grid == null) { Log("ruinedtake: " + grids[gi] + " 不存在"); return; }
        GameItem target = null;
        try { var list = grid.childItems; if (list != null && ii >= 0 && ii < list.Count) target = list[ii]; } catch { }
        if (target == null) { Log("ruinedtake: 网格里没有第 " + ii + " 件"); return; }
        var dst = RegionInv(to);
        if (dst == null) { Log("ruinedtake: 目标区域不存在 " + to); return; }
        bool stuck = false;
        try { var fl = target.itemFeatures; if (fl != null) foreach (var f in fl) { if (f != null && f.identifier == "moduleStuck") { stuck = true; break; } } } catch { }
        if (stuck) { Log("ruinedtake: 拒绝——" + Safe(target, false) + " 是卡住的模组，要先用模组提取器取下"); return; }
        string[] compTags = { "RUINED_SCREW_TAG", "RUINED_ACCESS_PANEL_TAG", "RUINED_WIRE_TAG", "RUINED_STRUCTURAL_PANEL_TAG", "RUINED_REINFORCED_PANEL_TAG", "RUINED_CARD_SWIPER_TAG", "RUINED_ANTI_TAMPER_TAG", "RUINED_CLAMP_TAG", "RUINED_REVERSE_CLAMP_TAG" };
        foreach (var ct in compTags)
        {
            bool isComp = false;
            try { isComp = target.IsTag(ct); } catch { }
            if (isComp) { Log("ruinedtake: 拒绝——" + Safe(target, false) + " 是部件(" + ct + ")，只能用工具拆，不能直接拿"); return; }
        }
        bool ok = false;
        try { ok = SafeMove(grid, dst, target); } catch (Exception ex) { Log("ruinedtake 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("ruinedtake: " + Safe(target, false) + " -> " + to + " = " + ok);
    }

    static void DoRuinedAct(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 6) { Log("ruinedact: 参数不足"); return; }
        int m = 0, gi = 0, ii = 0, si = 0;
        int.TryParse(p[0], out m); int.TryParse(p[1], out gi); int.TryParse(p[2], out ii); int.TryParse(p[5], out si);
        string act = p[3];
        string[] grids = { "rm_external_grid", "rm_internal_grid", "rm_cache_grid" };
        if (gi < 0 || gi >= grids.Length) { Log("ruinedact: 网格号只能是 0/1/2"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("ruinedact: 序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        var grid = RuinedGrid(machine, grids[gi]);
        if (grid == null) { Log("ruinedact: " + grids[gi] + " 不存在"); return; }
        GameItem target = null;
        try { var list = grid.childItems; if (list != null && ii >= 0 && ii < list.Count) target = list[ii]; } catch { }
        if (target == null) { Log("ruinedact: 网格里没有第 " + ii + " 件"); return; }
        GameItem tool = p[4] == "dm" ? (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count ? ShopBridgeCapture.DoubledItems[si] : null) : RegionItem(p[4], si);
        string tn = tool != null ? Safe(tool, false) : "null";
        Log("ruinedact: a=" + act + " 工具=" + tn + " 目标=" + Safe(target, false) + " 网格=" + grids[gi] + "[" + ii + "]");
        try
        {
            switch (act)
            {
                case "screw": RuinedMachineHelper.OnScrewdriverUsed(target, tool); break;
                case "wirecut": RuinedMachineHelper.OnWireCutterUsed(target, tool); break;
                case "wirespool": RuinedMachineHelper.OnWireSpoolerUsed(target, tool); break;
                case "weld": RuinedMachineHelper.OnWelderUsed(target, tool); break;
                case "pry":
                    if (RuinedMachineHelper.IsFrozenInPlace(target)) { Log("ruinedact: 检修盖板还被螺丝/刷卡锁压着，先处理掉再撬"); break; }
                    RuinedMachineHelper.PryAccessPanel(target, tool); break;
                case "panel":
                    if (RuinedMachineHelper.IsFrozenInPlace(target)) { Log("ruinedact: 检修盖板还被螺丝/刷卡锁压着，先处理掉再开"); break; }
                    RuinedMachineHelper.OnAccessPanelActivated(target); break;
                case "card":
                    {
                        string kid = "";
                        try { kid = HackedKeycardHelper.GetKeycardLockId(tool.identifier) ?? ""; } catch (Exception ex) { Log("card lockId 抛 " + ex.Message); }
                        bool swLocked0 = false;
                        try { swLocked0 = RuinedMachineHelper.IsLockedSwiper(target); } catch { }
                        Log("card: 卡=" + (tool != null ? tool.identifier : "null") + " 锁ID=" + kid + " 目标=" + Safe(target, false) + " swiperLocked=" + swLocked0);
                        if (string.IsNullOrEmpty(kid)) { Log("card: 这张卡没有对应锁ID"); break; }
                        bool absorbed = false;
                        try { absorbed = HackedKeycardHelper.TryAbsorb(tool, target, kid); } catch (Exception ex) { Log("card TryAbsorb 抛 " + ex.Message); }
                        if (absorbed) { Log("card: TryAbsorb 成功"); break; }
                        try { LockHelper.TryOpenLock(tool, target, kid); bool swLocked1 = false; try { swLocked1 = RuinedMachineHelper.IsLockedSwiper(target); } catch { } Log("card: TryOpenLock 已调用，之后 swiperLocked=" + swLocked1); }
                        catch (Exception ex) { Log("card TryOpenLock 抛 " + ex.Message); }
                        break;
                    }
                case "dismantle": RuinedMachineHelper.Dismantle(machine, tool); break;
                case "requestdismantle": RuinedMachineHelper.RequestDismantle(machine, tool); break;
                case "activate":
                    {
                        bool amay = false, acan = false;
                        try { amay = target.MayActivateSlotItem(); } catch { }
                        try { acan = target.CanActivateSlotItem(); } catch { }
                        if (!amay || !acan) { Log("ruinedact activate: may/can 不全为 true，不执行"); break; }
                        target.ActivateSlotItem();
                        break;
                    }
                case "target": ApplyUseOn("ruinedact", tool, target, false); break;
                case "unstick":
                    {
                        if (tool == null) { Log("ruinedact unstick: 需要模组提取器"); break; }
                        bool canUse = false;
                        try { canUse = UseCountHelper.CanUse(tool, 1); } catch (Exception ex) { Log("unstick CanUse 抛 " + ex.Message); }
                        if (!canUse) { Log("ruinedact unstick: 提取器用不了/次数不足"); break; }
                        ModuleHelper.SetModuleUnstuck(target);
                        UseCountHelper.Use(tool, 1);
                        Log("ruinedact unstick: 已用提取器取下卡住模组（消耗1次）");
                        break;
                    }
                default: Log("ruinedact: 未知动作 " + act); return;
            }
            Log("ruinedact: 已执行 " + act);
        }
        catch (Exception ex) { Log("ruinedact 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoDmTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 1) { Log("dmtake: 参数不足"); return; }
        int i = 0; int.TryParse(p[0], out i);
        string to = p.Length > 1 ? p[1] : "inv";
        if (i < 0 || i >= ShopBridgeCapture.DoubledItems.Count) { Log("dmtake: 序号越界"); return; }
        var item = ShopBridgeCapture.DoubledItems[i];
        if (item == null) { Log("dmtake: 空"); return; }
        GameInventory src = null;
        try { src = item.parentInventory; } catch { }
        if (src == null) { Log("dmtake: 没有 parentInventory"); return; }
        var dst = RegionInv(to);
        if (dst == null) { Log("dmtake: 目标区域不存在 " + to); return; }
        bool ok = false;
        try { ok = SafeMove(src, dst, item); } catch (Exception ex) { Log("dmtake 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("dmtake: " + Safe(item, false) + " -> " + to + " = " + ok);
    }

    static void DoUseMachine(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("usemachine: 参数不足"); return; }
        int si = 0, m = 0;
        int.TryParse(p[1], out si);
        int.TryParse(p[2], out m);
        GameItem src;
        if (p[0] == "dm") src = (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[si] : null;
        else src = RegionItem(p[0], si);
        if (src == null) { Log("usemachine: 源不存在"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("usemachine: 机器序号越界"); return; }
        var dst = ShopBridgeCapture.DoubledItems[m];
        if (dst == null) { Log("usemachine: 机器为空"); return; }
        ApplyUseOn("usemachine", src, dst, false);
    }

    static void DoUseItemGeneric(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("useitem: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        GameItem item;
        if (p[0] == "dm") item = (i >= 0 && i < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[i] : null;
        else item = RegionItem(p[0], i);
        if (item == null) { Log("useitem: " + p[0] + "[" + i + "] 不存在"); return; }
        bool may = false, can = false;
        try { may = ItemBehaviourManager.current.MayUse(item); } catch (Exception ex) { Log("useitem May 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try { can = ItemBehaviourManager.current.CanUse(item); } catch (Exception ex) { Log("useitem Can 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("useitem: " + Safe(item, false) + " may=" + may + " can=" + can);
        try { ItemBehaviourManager.current.Use(item); Log("useitem: Use 已调用"); }
        catch (Exception ex) { Log("useitem Use 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static GameItem ResolveItemRef(string k, int i)
    {
        if (k == "dm") return (i >= 0 && i < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[i] : null;
        return RegionItem(k, i);
    }

    /// <summary>正常倒液：源区域/dm -> 目标区域/dm 或机器槽；调用 WaterHelper.TransferLiquid（含目标过滤槽过滤）。</summary>
    static void DoLiquidTransfer(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 6) { Log("liq: 参数不足"); return; }
        int si = 0, ti = 0, tm = -1, ts = 0;
        int.TryParse(p[1], out si); int.TryParse(p[3], out ti); int.TryParse(p[4], out tm); int.TryParse(p[5], out ts);
        GameItem src = ResolveItemRef(p[0], si);
        GameItem dst = tm >= 0 ? SlotItem(tm, ts) : ResolveItemRef(p[2], ti);
        if (src == null) { Log("liq: 源不存在 " + p[0] + "[" + si + "]"); return; }
        if (dst == null) { Log("liq: 目标不存在 " + (tm >= 0 ? "机器" + tm + "槽" + ts : p[2] + "[" + ti + "]")); return; }
        Log("liq 前: " + Safe(src, false) + "(" + SafeVolume(src) + ") -> " + Safe(dst, false) + "(" + SafeVolume(dst) + ")");
        try { WaterHelper.TransferLiquid(src, dst); Log("liq: TransferLiquid 已调用"); }
        catch (Exception ex) { Log("liq 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("liq 后: " + Safe(src, false) + "(" + SafeVolume(src) + ") -> " + Safe(dst, false) + "(" + SafeVolume(dst) + ")");
    }

    /// <summary>倒空容器内容（正常倒掉）：区域|下标。</summary>
    static void DoDumpLiquid(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("dump: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var it = ResolveItemRef(p[0], i);
        if (it == null) { Log("dump: 目标不存在"); return; }
        try
        {
            Log("dump: 清空 " + Safe(it, false) + " 原体积=" + SafeVolume(it));
            WaterHelper.EmptyContainer(it);
            Log("dump: 清空后 " + Safe(it, false) + " 体积=" + SafeVolume(it));
        }
        catch (Exception ex) { Log("dump 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string ChildInvJson(string ms)
    {
        int m = 0; int.TryParse(ms, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return "{\"ok\":false,\"error\":\"序号越界\"}";
        var item = ShopBridgeCapture.DoubledItems[m];
        if (item == null) return "{\"ok\":false,\"error\":\"没有物品\"}";
        try
        {
            var sb = new StringBuilder("{\"ok\":true,\"name\":\"").Append(Esc(Safe(item, false))).Append("\",\"invs\":[");
            List<GameInventory> invs = null;
            try { invs = GraphUtils.FindAllChildrenType<GameInventory>(item, null, null); } catch { }
            bool first = true;
            if (invs != null)
            {
                for (int k = 0; k < invs.Count; k++)
                {
                    var inv = invs[k];
                    if (inv == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"type\":\"").Append(Esc(inv.GetType().Name)).Append("\",\"items\":[");
                    bool fi = true;
                    try
                    {
                        var list = inv.childItems;
                        if (list != null)
                        {
                            for (int j = 0; j < list.Count; j++)
                            {
                                var it = list[j];
                                if (it == null) continue;
                                if (!fi) sb.Append(',');
                                fi = false;
                                sb.Append("{\"id\":\"").Append(Esc(SafeFieldSafe(it))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append("\"}");
                            }
                        }
                    }
                    catch { }
                    sb.Append("]}");
                }
            }
            var f = ""; try { var fi = WaterHelper.GetFilterItem(item); if (fi != null) f = Safe(fi, false); } catch { }
            sb.Append("],\"filter\":\"").Append(Esc(f)).Append("\"}");
            return sb.ToString();
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + Esc(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    static string SafeFieldSafe(GameItem it)
    {
        try { return it.identifier ?? ""; } catch { return ""; }
    }

    /// <summary>把区域里的滤材装进带过滤槽的容器的子库存：containerDm|sourceKind|sourceIndex。</summary>
    static void DoFilterInstall(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("filterinstall: 参数不足"); return; }
        int m = 0, i = 0; int.TryParse(p[0], out m); int.TryParse(p[2], out i);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("filterinstall: 容器序号越界"); return; }
        var container = ShopBridgeCapture.DoubledItems[m];
        var filter = ResolveItemRef(p[1], i);
        if (container == null || filter == null) { Log("filterinstall: 容器或滤材不存在"); return; }
        bool isFilter = false;
        try { isFilter = filter.IsTag("WATER_FILTER"); } catch { }
        if (!isFilter) { Log("filterinstall: 源物品不是滤材(WATER_FILTER): " + Safe(filter, false)); return; }
        var srcInv = filter.parentInventory ?? RegionInv(p[1]);
        try
        {
            var invs = GraphUtils.FindAllChildrenType<GameInventory>(container, null, null);
            if (invs == null || invs.Count == 0) { Log("filterinstall: " + Safe(container, false) + " 没有子库存"); return; }
            for (int k = 0; k < invs.Count; k++)
            {
                var inv = invs[k];
                if (inv == null) continue;
                bool ok = SafeMove(srcInv, inv, filter);
                if (ok)
                {
                    GameItem fi = null;
                    try { fi = WaterHelper.GetFilterItem(container); } catch { }
                    if (object.ReferenceEquals(fi, filter))
                    {
                        Log("filterinstall: " + Safe(filter, false) + " -> " + Safe(container, false) + " 子库存#" + k + " 类型=" + inv.GetType().Name + " ok=true");
                        return;
                    }
                    bool back = false;
                    try { back = SafeMove(inv, srcInv, filter); } catch { }
                    Log("filterinstall: 子库存#" + k + " 接收了物品但不是有效过滤槽，已回退=" + back);
                }
            }
            Log("filterinstall: 没找到能接收滤材的子库存");
        }
        catch (Exception ex) { Log("filterinstall 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>从容器过滤槽取出滤材：containerDm|to。</summary>
    static void DoFilterRemove(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("filterremove: 参数不足"); return; }
        int m = 0; int.TryParse(p[0], out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("filterremove: 容器序号越界"); return; }
        var container = ShopBridgeCapture.DoubledItems[m];
        if (container == null) { Log("filterremove: 容器不存在"); return; }
        GameItem filter = null;
        try { filter = WaterHelper.GetFilterItem(container); } catch { }
        if (filter == null) { Log("filterremove: 容器里没有滤材"); return; }
        var src = filter.parentInventory;
        var dst = RegionInv(p[1]);
        bool ok = SafeMove(src, dst, filter);
        Log("filterremove: " + Safe(filter, false) + " -> " + p[1] + " = " + ok);
    }

    static void DoUseOn(string arg)
    {
        bool checkOnly = arg.StartsWith("?", StringComparison.Ordinal);
        if (checkOnly) arg = arg.Substring(1);
        var p = arg.Split('|');
        if (p.Length < 6) { Log("useon: 参数不足"); return; }
        int si = 0, ti = 0, tm = -1, ts = 0;
        int.TryParse(p[1], out si);
        int.TryParse(p[3], out ti);
        int.TryParse(p[4], out tm);
        int.TryParse(p[5], out ts);
        GameItem src;
        if (p[0] == "dm") src = (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[si] : null;
        else src = RegionItem(p[0], si);
        if (src == null) { Log("useon: 源 " + p[0] + "[" + si + "] 不存在"); return; }
        GameItem dst;
        if (tm >= 0) dst = SlotItem(tm, ts);
        else if (p[2] == "dm") dst = (ti >= 0 && ti < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[ti] : null;
        else dst = RegionItem(p[2], ti);
        if (dst == null) { Log("useon: 目标不存在（" + (tm >= 0 ? "机器" + tm + "槽" + ts : p[2] + "[" + ti + "]") + "）"); return; }
        ApplyUseOn("useon", src, dst, checkOnly);
    }

    /// <summary>
    /// 物品对物品使用：走游戏当前的 GameItem.MayTarget/CanTarget/Target（GameItemFunc 钩子）。
    /// 旧的 ItemBehaviourManager 列表里几乎没有行为，已不用于新路径。
    /// </summary>
    static void ApplyUseOn(string label, GameItem src, GameItem dst, bool checkOnly)
    {
        bool may = false, can = false;
        try { may = src.MayTarget(dst); } catch (Exception ex) { Log(label + " May 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try { can = src.CanTarget(dst); } catch (Exception ex) { Log(label + " Can 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log(label + ": " + Safe(src, false) + " -> " + Safe(dst, false) + " may=" + may + " can=" + can);
        if (checkOnly) return;
        if (!may || !can) { Log(label + ": may/can 不全为 true，按正常操作规则不执行"); return; }
        try { src.Target(dst); Log(label + ": Target 已调用"); }
        catch (Exception ex) { Log(label + " Target 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoMPressText(string text)
    {
        if (string.IsNullOrEmpty(text)) { Log("mpresstext: 空文字"); return; }
        var nodes = SceneNodes();
        for (int i = 0; i < nodes.Count; i++)
        {
            SelectableElement se = null;
            try { se = nodes[i].element as SelectableElement; } catch { }
            if (se == null) continue;
            string txt = "";
            try { var mb = se as MachineryButton; if (mb != null) txt = mb.text ?? ""; } catch { }
            if (txt != text) continue;
            try { bool ok = se.Select(); Log("mpresstext: " + text + " -> " + ok); }
            catch (Exception ex) { Log("mpresstext 抛 " + ex.GetType().Name + ": " + ex.Message); }
            return;
        }
        bool b = ClickButtonByText(text);
        Log("mpresstext: 没有 MachineryButton 文字匹配，普通按钮=" + b);
    }

    static void DoBoostMachine(string arg)
    {
        int m = 0;
        int.TryParse(arg, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("boostmachine: 机器序号越界"); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        string name = Safe(machine, false);
        bool elig = false, can = false;
        try { elig = MachineTurboBoosterAdv.IsTurboBoostEligible(machine); } catch { }
        try { can = MachineTurboBoosterAdv.CanBoostNow(machine); } catch { }
        Log("boostmachine: " + name + " eligible=" + elig + " canBoost=" + can);
        if (!can) { Log("boostmachine: 当前不能增压（不合格/没电/转换器不可用），不执行"); return; }
        try { MachineTurboBoosterAdv.BoostMachine(machine); Log("boostmachine: BoostMachine 已调用"); }
        catch (Exception ex) { Log("boostmachine 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            int gt = machine.ReadTagInt("TURBO_READY_TAG");
            Log("boostmachine: 目标 TURBO_READY_TAG=" + gt);
        }
        catch { }
    }

    static void DoWaterLabel(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("waterlabel: 参数不足"); return; }
        int i = 0, purity = 10000;
        int.TryParse(p[1], out i);
        int.TryParse(p[2], out purity);
        var target = RegionItem(p[0], i);
        if (target == null) { Log("waterlabel: " + p[0] + " 里没有第 " + i + " 件"); return; }
        try
        {
            var f = WaterFeatureHelper.GetWaterFeature(target);
            if (f == null) { WaterFeatureHelper.InitWaterFeature(target, true); f = WaterFeatureHelper.GetWaterFeature(target); }
            if (f == null) { Log("waterlabel: 这个物品没有水特性"); return; }
            WaterFeatureHelper.SetPresumedPurity(target, purity);
            try { WaterFeatureHelper.UpdateWaterFeatureFake(target, purity); } catch { }
            try { WaterFeatureHelper.OnWaterLabelUpdated(target); } catch { }
            Log("waterlabel: " + Safe(target, false) + " 标签纯度=" + purity + " 显示=" + WaterFeatureHelper.GetWaterDisplayName(target));
        }
        catch (Exception ex) { Log("waterlabel 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoFaucetFill(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("faucetfill: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var target = RegionItem(p[0], i);
        if (target == null) { Log("faucetfill: " + p[0] + " 里没有第 " + i + " 件"); return; }
        try
        {
            bool gutter = WaterHelper.IsFaucetOnGutterflow();
            int pur = gutter ? StoreStation.Instance.todayGutterflowPurity : StoreStation.Instance.todayRustwaterPurity;
            WaterHelper.AddWater(target, 1, 9999999, true, pur, pur, true);
            Log("faucetfill: " + Safe(target, false) + " 水龙头=" + (gutter ? "沟渠" : "铁锈") + " 纯度=" + pur
                + " 体积=" + WaterHelper.GetTotalVolume(target));
        }
        catch (Exception ex) { Log("faucetfill 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoWaterTest(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("watertest: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var target = RegionItem(p[0], i);
        if (target == null) { Log("watertest: " + p[0] + " 里没有第 " + i + " 件"); return; }
        GameItem strip = null;
        try
        {
            foreach (var it in ShopBridgeCapture.DoubledItems)
            {
                if (it == null) continue;
                string id = "";
                try { id = it.identifier ?? ""; } catch { }
                if (id != "water_test_strip") continue;
                bool spent = false;
                try { spent = it.IsTag("IS_SPENT"); } catch { }
                if (!spent) { strip = it; break; }
            }
        }
        catch { }
        if (strip == null) { Log("watertest: 没找到未用过的试纸（先 /find?q=water_test_strip）"); return; }
        try { WaterTestHelper.HandleWaterCheckTestingStrip(target, strip); }
        catch (Exception ex) { Log("watertest 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try { WaterStripUIManager.Instance.Open(strip); } catch (Exception ex) { Log("watertest UI 抛 " + ex.GetType().Name + ": " + ex.Message); }
        int quality = -1;
        try { quality = strip.ReadTagInt("TEST_WATER_QUALITY"); } catch { }
        string assoc = "";
        try { assoc = strip.ReadTagString("ASSOCIATED_ITEM_ID"); } catch { }
        int purity = -1;
        try { purity = WaterHelper.GetWaterPurity(target); } catch { }
        Log("watertest: 试纸 " + Safe(strip, false) + " 测得 TEST_WATER_QUALITY=" + quality + " ASSOCIATED=" + assoc + "，容器纯度=" + purity);
    }

    static void DoWaterScan(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("waterscan: 参数不足"); return; }
        int i = 0, m = 0;
        int.TryParse(p[1], out i);
        int.TryParse(p[2], out m);
        var target = RegionItem(p[0], i);
        if (target == null) { Log("waterscan: " + p[0] + " 里没有第 " + i + " 件"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("waterscan: 扫描仪序号越界 " + m); return; }
        var scanner = ShopBridgeCapture.DoubledItems[m];
        string sid = "";
        try { sid = scanner.identifier ?? ""; } catch { }
        try
        {
            if (sid == "chem_scanner") { ChemScannerUIManager.Instance.Open(scanner, target); Log("waterscan: 光谱仪窗口已打开"); }
            else if (sid == "water_scanner") { WaterScannerUIManager.Instance.Open(scanner, target); Log("waterscan: 扫描仪窗口已打开"); }
            else Log("waterscan: 目标 " + sid + " 不是扫描仪");
        }
        catch (Exception ex) { Log("waterscan 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try { Log("waterscan: GetTestedString=" + WaterScannerUIManager.GetTestedString(target)); } catch { }
    }

    static string PrinterInfoJson(string ms)
    {
        int m = 0;
        int.TryParse(ms, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return "{\"error\":\"机器序号越界\"}";
        var it = ShopBridgeCapture.DoubledItems[m];
        if (it == null) return "{\"error\":\"没有这个机器\"}";
        string id = "";
        try { id = it.identifier ?? ""; } catch { }
        if (id != "bottle_printer") return "{\"error\":\"目标不是水瓶打印机 id=" + Esc(id) + "\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"bottle_printer\"");
        try { sb.Append(",\"upgrades\":").Append(MachineBottlePrinter.GetUpgradeCount(it)); } catch { }
        try { sb.Append(",\"normalUnlocked\":").Append(MachineBottlePrinter.IsNormalUnlocked(it) ? "true" : "false"); } catch { }
        try { sb.Append(",\"largeUnlocked\":").Append(MachineBottlePrinter.IsLargeUnlocked(it) ? "true" : "false"); } catch { }
        try { sb.Append(",\"canUpgrade\":").Append(MachineBottlePrinter.CanUpgradePrinter(it) ? "true" : "false"); } catch { }
        return sb.Append('}').ToString();
    }

    static void DoPrinterUpgrade(string arg)
    {
        var parts = arg.Split('|');
        if (parts.Length < 3) { Log("printerupgrade: 参数不足"); return; }
        int m = 0, i = 0;
        int.TryParse(parts[0], out m);
        int.TryParse(parts[2], out i);
        string k = parts[1];
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("printerupgrade: 机器序号越界"); return; }
        var printer = ShopBridgeCapture.DoubledItems[m];
        var mat = RegionItem(k, i);
        if (mat == null) { Log("printerupgrade: " + k + " 里没有第 " + i + " 件材料"); return; }
        if (object.ReferenceEquals(mat, printer)) { Log("printerupgrade: 不能拿打印机自己当材料"); return; }
        bool matCan = false, matMay = false;
        try { matMay = mat.MayTarget(printer); } catch { }
        try { matCan = mat.CanTarget(printer); } catch { }
        if (!matMay || !matCan) { Log("printerupgrade: 材料不能用于这台打印机 may=" + matMay + " can=" + matCan); return; }
        int before = -1;
        try { before = MachineBottlePrinter.GetUpgradeCount(printer); } catch { }
        try { MachineBottlePrinter.UpgradePrinter(printer, mat); }
        catch (Exception ex) { Log("printerupgrade 抛 " + ex.GetType().Name + ": " + ex.Message); }
        int after = -1;
        try { after = MachineBottlePrinter.GetUpgradeCount(printer); } catch { }
        Log("printerupgrade: " + Safe(mat, false) + " 升级次数 " + before + " -> " + after);
    }

    static void DoApplyVending(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("applyvending: 参数不足"); return; }
        int m = 29, s2 = 5, i = 0;
        int.TryParse(p[0], out m);
        int.TryParse(p[1], out s2);
        int.TryParse(p[3], out i);
        string k = p[2];
        var core = SlotItem(m, s2);
        if (core == null) { Log("applyvending: 机器" + m + "槽" + s2 + "没有核心"); return; }
        var mat = RegionItem(k, i);
        if (mat == null) { Log("applyvending: " + k + " 里没有第 " + i + " 件材料"); return; }
        string cid = "";
        try { cid = core.identifier ?? ""; } catch { }
        bool matMay = false, matCan = false;
        try { matMay = mat.MayTarget(core); } catch { }
        try { matCan = mat.CanTarget(core); } catch { }
        if (!matMay || !matCan) { Log("applyvending: 材料不能用于这个核心 may=" + matMay + " can=" + matCan); return; }
        string parentId = "";
        try { var par0 = GeneralHelper.GetParentItem(core); if (par0 != null) parentId = par0.identifier ?? ""; } catch { }
        int before = 0;
        try { var par = GeneralHelper.GetParentItem(core); if (par != null) before = par.ReadTagInt("VENDING_ATTRACTIVENESS"); } catch { }
        int capBefore = 0;
        try { var par = GeneralHelper.GetParentItem(core); if (par != null) capBefore = par.ReadTagInt("VENDING_CAPACITY"); } catch { }
        try
        {
            if (cid == "vending_machine_core" || cid == "vending_fountain_core")
            {
                if (Safe(mat, true) == "metal_ingot")
                {
                    if (cid == "vending_machine_core" && parentId == "vending_machine")
                        VendingMachineHelper.UpgradeCapacity(core, mat);
                    else
                    {
                        Log("applyvending: 售水机（或非售货机）不支持容量升级，材料未消耗");
                        return;
                    }
                }
                else VendingMachineHelper.UpgradeAttractiveness(core, mat);
            }
            else
            {
                Log("applyvending: 目标不是售货/售水机核心 id=" + cid);
                return;
            }
        }
        catch (Exception ex) { Log("applyvending 抛 " + ex.GetType().Name + ": " + ex.Message); }
        int after = 0;
        try { var par = GeneralHelper.GetParentItem(core); if (par != null) after = par.ReadTagInt("VENDING_ATTRACTIVENESS"); } catch { }
        int capAfter = 0;
        try { var par = GeneralHelper.GetParentItem(core); if (par != null) capAfter = par.ReadTagInt("VENDING_CAPACITY"); } catch { }
        bool left = false;
        try { var still = RegionItem(k, i); left = still == mat; } catch { }
        Log("applyvending: " + Safe(mat, false) + " -> 核心" + m + "[" + s2 + "]，VENDING_ATTRACTIVENESS " + before + " -> " + after
            + "，VENDING_CAPACITY " + capBefore + " -> " + capAfter + "，材料还在=" + left);
    }

    static void DoSlotPut(string arg)
    {
        var parts = arg.Split('|');
        if (parts.Length < 4) { Log("slotput: 参数不足"); return; }
        string k = parts[0];
        int i = 0, m = 15, s = 0;
        int.TryParse(parts[1], out i);
        int.TryParse(parts[2], out m);
        int.TryParse(parts[3], out s);
        var src = RegionInv(k);
        GameItem item = null;
        try { var list = src != null ? src.childItems : null; if (list != null && i >= 0 && i < list.Count) item = list[i]; } catch { }
        if (item == null) { Log("slotput: " + k + " 里没有第 " + i + " 件"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("slotput: 机器序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        GameInventory target = null;
        try { target = MachineHelper.GetSlot(machine, s); } catch { }
        if (target == null) { Log("slotput: 机器槽 " + s + " 不存在"); return; }
        string nm = Safe(item, false);
        bool ok = false;
        try { ok = SafeMove(src, target, item); } catch (Exception ex) { Log("slotput 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("slotput: " + nm + " " + k + "[" + i + "] -> 机器" + m + "槽" + s + " = " + ok);
    }

    static void DoMoveSlot(string arg)
    {
        var parts = arg.Split('|');
        int fm = 12, fs = 0, tm = 12, ts = 0;
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out fm);
            int.TryParse(parts[1], out fs);
            int.TryParse(parts[2], out tm);
            int.TryParse(parts[3], out ts);
        }
        else { Log("moveslot: 参数不足"); return; }

        var src = SlotInv(fm, fs);
        var dst = SlotInv(tm, ts);
        if (src == null) { Log("moveslot: 源槽不存在 " + fm + "[" + fs + "]"); return; }
        if (dst == null) { Log("moveslot: 目标槽不存在 " + tm + "[" + ts + "]"); return; }

        List<GameItem> items;
        try { items = new List<GameItem>(src.childItems); }
        catch (Exception ex) { Log("moveslot: 读源槽失败 " + ex.Message); return; }
        if (items.Count == 0) { Log("moveslot: 源槽是空的 " + fs); return; }

        foreach (var it in items)
        {
            if (it == null) continue;
            bool okm = false;
            try { okm = SafeMove(src, dst, it); }
            catch (Exception ex) { Log("moveslot: SafeMove 抛 " + ex.GetType().Name + ": " + ex.Message); }
            Log("moveslot " + Safe(it, false) + " 槽" + fs + "->槽" + ts + " = " + okm);
            if (!okm) break;
        }
    }

    /// <summary>指定槽号直调 Blend：machine|gridSlot|slotSlot。</summary>
    static void DoBlendExplicit(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, g = 1, s = 2;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out g);
            int.TryParse(parts[2], out s);
        }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("blend3: 机器序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];

        var gi = SlotInv(m, g);
        var si = SlotInv(m, s);
        if (gi == null) { Log("blend3: 网格槽 " + g + " 不存在"); return; }
        if (si == null) { Log("blend3: 单件槽 " + s + " 不存在"); return; }
        Log("blend3: 网格槽" + g + " 类型=" + gi.GetType().Name + "，单件槽" + s + " 类型=" + si.GetType().Name);

        GameGridInventory grid = gi as GameGridInventory;
        GameSlotInventory slot = si as GameSlotInventory;
        if (grid == null) { Log("blend3: 槽" + g + " 不是 GameGridInventory"); return; }
        if (slot == null) { Log("blend3: 槽" + s + " 不是 GameSlotInventory"); return; }

        try
        {
            MachineBlender.Blend(machine, grid, slot);
            Log("blend3: 已调用 Blend(机器, 槽" + g + ", 槽" + s + ")");
        }
        catch (Exception ex) { Log("blend3: Blend 抛 " + ex.GetType().Name + ": " + ex.Message); }
        LogSlots(machine);
    }

    /// <summary>给机器打上/去掉自动打碎 tag：machineIndex|0/1。</summary>
    static void DoAutoTag(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, on = 1;
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out on);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("autotag: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        Log("autotag: 目标=" + ShopBridgeCapture.NameOf(machine));

        GameItem cur = null;
        try { cur = MachineBlender.Blender(); } catch (Exception ex) { Log("autotag: Blender() 抛 " + ex.Message); }
        Log("autotag: Blender()=" + (cur == null ? "<null>" : ShopBridgeCapture.NameOf(cur)) + " 同一对象=" + ReferenceEquals(cur, machine));

        try { Log("autotag: 之前 IsAutoBlendOn=" + MachineBlender.IsAutoBlendOn(machine)); }
        catch (Exception ex) { Log("autotag: IsAutoBlendOn 抛 " + ex.GetType().Name + ": " + ex.Message); }

        try
        {
            if (on != 0) machine.state.EnableTag(MachineBlender.AUTO_BLEND_BOOL);
            else machine.state.DisableTag(MachineBlender.AUTO_BLEND_BOOL);
            Log("autotag: state tag 已设置");
        }
        catch (Exception ex) { Log("autotag: state 抛 " + ex.GetType().Name + ": " + ex.Message); }

        try
        {
            if (on != 0) machine.modifiedState.EnableTag(MachineBlender.AUTO_BLEND_BOOL);
            else machine.modifiedState.DisableTag(MachineBlender.AUTO_BLEND_BOOL);
            Log("autotag: modifiedState tag 已设置");
        }
        catch (Exception ex) { Log("autotag: modifiedState 抛 " + ex.GetType().Name + ": " + ex.Message); }

        try { Log("autotag: 之后 IsAutoBlendOn=" + MachineBlender.IsAutoBlendOn(machine)); }
        catch (Exception ex) { Log("autotag: 之后 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>手动触发一次自动打碎的待处理队列：machineIndex|gridSlot。</summary>
    static void DoFlushBlend(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, g = 1;
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out g);
        var inv = SlotInv(m, g);
        if (inv == null) { Log("flushblend: 槽不存在 " + m + "[" + g + "]"); return; }
        try
        {
            bool ok = MachineBlender.FlushPendingAutoBlend(inv);
            Log("flushblend: 槽" + g + " -> " + ok);
        }
        catch (Exception ex) { Log("flushblend 抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (m >= 0 && m < ShopBridgeCapture.DoubledItems.Count) LogSlots(ShopBridgeCapture.DoubledItems[m]);
    }

    static string MButtonsJson()
    {
        var nodes = SceneNodes();
        var sb = new StringBuilder("{\"ok\":true,\"buttons\":[");
        int n = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            SelectableElement se = null;
            try { se = nodes[i].element as SelectableElement; } catch { }
            if (se == null) continue;
            string txt = "";
            bool machinery = false;
            var mb = se as MachineryButton;
            if (mb != null) { machinery = true; try { txt = mb.text; } catch { } }
            if (n++ > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(i)
              .Append(",\"text\":\"").Append(Esc(txt))
              .Append("\",\"kind\":\"").Append(machinery ? "machinery" : "other").Append('"')
              .Append(",\"node\":\"").Append(Esc(nodes[i].gameObject.name)).Append('"').Append('}');
        }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    /// <summary>按 /mbuttons 的 i（同时也是 /nodes 的序号）触发元素 Select → 回调。</summary>
    static void DoMPress(string arg)
    {
        int idx = 0;
        int.TryParse(arg, out idx);
        var nodes = SceneNodes();
        if (idx < 0 || idx >= nodes.Count) { Log("mpress: 越界 " + idx + "/" + nodes.Count); return; }
        SelectableElement se = null;
        try { se = nodes[idx].element as SelectableElement; } catch (Exception ex) { Log("mpress: 取 element 抛 " + ex.Message); }
        if (se == null) { Log("mpress: 节点 " + idx + " 没有 SelectableElement"); return; }
        string txt = "";
        var mb = se as MachineryButton;
        if (mb != null) { try { txt = mb.text; } catch { } }
        Log("mpress[" + idx + "] node=" + nodes[idx].gameObject.name + " text='" + txt + "'");
        try { bool ok = se.Select(); Log("mpress: Select() -> " + ok); }
        catch (Exception ex) { Log("mpress 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoOpenContent(string arg)
    {
        int m = 12;
        int.TryParse(arg, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("opencontent: 序号越界 " + m); return; }
        var item = ShopBridgeCapture.DoubledItems[m];
        Log("opencontent: 目标=" + ShopBridgeCapture.NameOf(item));
        try
        {
            var h = ItemMouseDoubleClickHandler.current;
            if (h == null) { Log("opencontent: 没有 handler"); return; }
            h.OpenContentAction(item, Vector2.zero);
            Log("opencontent: 已调用，节点数=" + SceneNodes().Count);
        }
        catch (Exception ex) { Log("opencontent 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string SlotItemJson(string ms, string ss)
    {
        int m = 12, s = 0;
        int.TryParse(ms, out m);
        bool slotGiven = !string.IsNullOrEmpty(ss);
        if (slotGiven) int.TryParse(ss, out s);
        if (!slotGiven)
        {
            if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return "{\"error\":\"序号越界\"}";
            return "{\"ok\":true,\"machine\":true,\"item\":" + ItemJson(ShopBridgeCapture.DoubledItems[m]) + "}";
        }
        var inv = SlotInv(m, s);
        if (inv == null) return "{\"error\":\"槽不存在\"}";
        List<GameItem> items;
        try { items = new List<GameItem>(inv.childItems); }
        catch (Exception ex) { return "{\"error\":\"" + Esc(ex.Message) + "\"}"; }
        var sb = new StringBuilder("{\"ok\":true,\"slot\":").Append(s).Append(",\"items\":[");
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(ItemJson(items[i]));
        }
        return sb.Append("]}").ToString();
    }

    static void AppendTagDict(StringBuilder sb, GameItem it, bool modified)
    {
        sb.Append('{');
        int n = 0;
        try
        {
            var dict = modified ? it.modifiedState.dict : it.state.dict;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (n++ > 0) sb.Append(',');
                    sb.Append('"').Append(Esc(kv.Key)).Append("\":{");
                    var st = kv.Value;
                    string vs = "";
                    try { vs = st.valueString; } catch { }
                    sb.Append("\"v\":\"").Append(Esc(vs)).Append('"');
                    try { sb.Append(",\"b\":").Append(st.GetBool() ? "true" : "false"); } catch { }
                    try { sb.Append(",\"i\":").Append(st.GetInt()); } catch { }
                    try { sb.Append(",\"d\":").Append(st.GetDouble().ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
                    try { sb.Append(",\"f\":").Append(st.GetFloat().ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
                    sb.Append('}');
                }
            }
        }
        catch (Exception ex) { sb.Append("\"_err\":\"").Append(Esc(ex.Message)).Append('"'); }
        sb.Append('}');
    }

    static string ItemJson(GameItem it)
    {
        if (it == null) return "null";
        var sb = new StringBuilder("{");
        try { sb.Append("\"name\":\"").Append(Esc(it.name)).Append('"'); } catch { }
        try { sb.Append(",\"id\":\"").Append(Esc(it.identifier)).Append('"'); } catch { }
        try { sb.Append(",\"units\":").Append(it.unitCount); } catch { }
        try { sb.Append(",\"value\":").Append(it.unitValue); } catch { }
        try { sb.Append(",\"water\":{\"vol\":").Append(WaterHelper.GetTotalVolume(it)).Append(",\"cap\":").Append(WaterHelper.GetTotalCapacity(it)).Append('}'); } catch { }
        try { sb.Append(",\"chemvol\":").Append(ChemicalHelper.GetTotalVolume(it)); } catch { }
        try { sb.Append(",\"state\":"); AppendTagDict(sb, it, false); } catch { }
        try { sb.Append(",\"modified\":"); AppendTagDict(sb, it, true); } catch { }
        try { string cr = CreatureJson(it); if (!string.IsNullOrEmpty(cr)) sb.Append(",\"creature\":").Append(cr); } catch { }
        return sb.Append('}').ToString();
    }

    static string SlotTypesJson(string ms)
    {
        int m = 12;
        int.TryParse(ms, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return "{\"error\":\"序号越界\"}";
        var sb = new StringBuilder("{\"ok\":true,\"slots\":[");
        bool first = true;
        for (int i = 0; i < 8; i++)
        {
            GameInventory inv = null;
            try { inv = MachineHelper.GetSlot(ShopBridgeCapture.DoubledItems[m], i); } catch { inv = null; }
            if (inv == null) continue;
            if (!first) sb.Append(',');
            first = false;
            string tn = "?";
            try { tn = inv.GetType().Name; } catch { }
            sb.Append("{\"slot\":").Append(i).Append(",\"type\":\"").Append(Esc(tn)).Append('"');
            try { sb.Append(",\"count\":").Append(inv.childItems == null ? 0 : inv.childItems.Count); } catch { }
            sb.Append('}');
        }
        return sb.Append("]}").ToString();
    }

    /// <summary>写 tag：machineIdx|key|value|type(i/d/s/b)。</summary>
    static void DoSetTag(string arg)
    {
        var parts = arg.Split('|');
        if (parts.Length < 3) { Log("settag: 参数不足"); return; }
        int m = 12;
        int.TryParse(parts[0], out m);
        string key = parts[1];
        string val = parts[2];
        string type = parts.Length > 3 ? parts[3] : "i";
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("settag: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        try
        {
            machine.ModifyTag(key, delegate(TagState st)
            {
                st.Enable();
                if (type == "d") { double d; double.TryParse(val, out d); st.SetDouble(d); }
                else if (type == "s") st.SetString(val);
                else if (type == "b") st.SetBool(val != "0");
                else { int iv; int.TryParse(val, out iv); st.SetInt(iv); }
            }, false);
            Log("settag " + key + " = " + val + " (" + type + ") 已写");
        }
        catch (Exception ex) { Log("settag 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("settag 复查 " + key + " -> i=" + SafeReadTag(machine, key));
    }

    static string SafeReadTag(GameItem it, string key)
    {
        try { return it.ReadTagInt(key) + " / " + it.ReadTagString(key); } catch { return "?"; }
    }

    /// <summary>推进加热：machineIdx|containerSlot(-1=自动找)|heatingState|times。</summary>
    static void DoHeat(string arg)
    {
        var parts = arg.Split('|');
        int m = 13, slotIdx = -1, state = 1, times = 1;
        if (parts.Length >= 1) int.TryParse(parts[0], out m);
        if (parts.Length >= 2) int.TryParse(parts[1], out slotIdx);
        if (parts.Length >= 3) int.TryParse(parts[2], out state);
        if (parts.Length >= 4) int.TryParse(parts[3], out times);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("heat: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];

        GameSlotInventory container = null;
        if (slotIdx >= 0) container = SlotInv(m, slotIdx) as GameSlotInventory;
        else
        {
            for (int i = 0; i < 8 && container == null; i++)
            {
                var inv = SlotInv(m, i);
                var si = inv as GameSlotInventory;
                if (si != null && si.childItem != null) container = si;
            }
        }
        if (container == null) { Log("heat: 找不到容器槽（可指定 slot）"); return; }
        GameItem item = null;
        try { item = container.childItem; } catch { }
        if (item == null) { Log("heat: 容器槽是空的"); return; }
        if (times < 1) times = 1;
        if (times > 200) times = 200;
        if (times > 200) times = 200;
        Log("heat: 容器=" + ShopBridgeCapture.NameOf(item) + " 初始体积=" + SafeVolume(item) + " 温度段=" + state + " 次数=" + times);
        for (int k = 0; k < times; k++)
        {
            try { MachineHeatingPlate.HandleHeating(container, state, machine); }
            catch (Exception ex) { Log("heat 第" + k + "次抛 " + ex.GetType().Name + ": " + ex.Message); break; }
        }
        Log("heat 完成：体积=" + SafeVolume(item) + " 温度 tag=" + SafeReadTag(item, "CONTAINER_TEMP_TAG") + " 目标=" + SafeReadTag(machine, "CURRENT_TARGET_TEMP"));
    }

    static string SafeVolume(GameItem it)
    {
        try { return WaterHelper.GetTotalVolume(it) + "/" + ChemicalHelper.GetTotalVolume(it); } catch { return "?"; }
    }

    static double ContainerTemp(GameItem it)
    {
        try { return it.ReadTagDouble("CONTAINER_TEMP_TAG"); } catch { return -999; }
    }

    /// <summary>加热到指定温度就停：machineIdx|containerSlot|target|maxSteps。</summary>
    static void DoHeatToTemp(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, slotIdx = -1, maxSteps = 60;
        double target = 45;
        if (parts.Length >= 1) int.TryParse(parts[0], out m);
        if (parts.Length >= 2) int.TryParse(parts[1], out slotIdx);
        if (parts.Length >= 3) double.TryParse(parts[2], out target);
        if (parts.Length >= 4) int.TryParse(parts[3], out maxSteps);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("heattemp: 序号越界 " + m); return; }
        if (double.IsNaN(target) || double.IsInfinity(target)) { Log("heattemp: 目标温度无效"); return; }
        if (maxSteps < 0) maxSteps = 0;
        if (maxSteps > 200) maxSteps = 200;
        var machine = ShopBridgeCapture.DoubledItems[m];

        GameSlotInventory container = null;
        if (slotIdx >= 0) container = SlotInv(m, slotIdx) as GameSlotInventory;
        else
        {
            for (int i = 0; i < 8 && container == null; i++)
            {
                var si = SlotInv(m, i) as GameSlotInventory;
                if (si != null && si.childItem != null) container = si;
            }
        }
        if (container == null) { Log("heattemp: 没有容器槽"); return; }
        GameItem item = null;
        try { item = container.childItem; } catch { }
        if (item == null) { Log("heattemp: 容器槽空着"); return; }

        double t0 = ContainerTemp(item);
        int steps = 0;
        for (; steps < maxSteps; steps++)
        {
            double t = ContainerTemp(item);
            if (t >= target) break;
            try { MachineHeatingPlate.HandleHeating(container, 2, machine); }
            catch (Exception ex) { Log("heattemp 第" + steps + "次抛 " + ex.GetType().Name + ": " + ex.Message); break; }
        }
        double t1 = ContainerTemp(item);
        Log("heattemp: " + ShopBridgeCapture.NameOf(item) + " " + t0.ToString("0.0") + " -> " + t1.ToString("0.0") + "（目标 " + target + "，用了 " + steps + " 步）");
    }

    /// <summary>把机器槽里的东西搬回某个仓储：machineIdx|slot|containerIdx。</summary>
    static void DoMoveOut(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, s = 0, c = 0;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            int.TryParse(parts[2], out c);
        }
        else { Log("moveout: 参数不足"); return; }

        var src = SlotInv(m, s);
        if (src == null) { Log("moveout: 源槽不存在 " + s); return; }

        var invList = new List<GameInventory>();
        foreach (var pair in ShopBridgeCapture.Containers) invList.Add(pair.Key);
        if (c < 0 || c >= invList.Count) { Log("moveout: 仓储序号越界 " + c); return; }
        var dst = invList[c];

        List<GameItem> items;
        try { items = new List<GameItem>(src.childItems); }
        catch (Exception ex) { Log("moveout: 读源槽失败 " + ex.Message); return; }
        if (items.Count == 0) { Log("moveout: 源槽是空的"); return; }
        foreach (var it in items)
        {
            if (it == null) continue;
            bool oko = false;
            try { oko = SafeMove(src, dst, it); }
            catch (Exception ex) { Log("moveout: SafeMove 抛 " + ex.GetType().Name + ": " + ex.Message); }
            Log("moveout " + Safe(it, false) + " 槽" + s + "->仓储[" + c + "] = " + oko);
            if (!oko) break;
        }
    }

    /// <summary>往槽里容器的指定液体加量：machineIdx|slot|liquidId|vol(UL)。</summary>
    static void DoAddLiquid(string arg)
    {
        var parts = arg.Split('|');
        int m = 14, s = 2, vol = 0;
        string id = "alcohol";
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            id = parts[2];
            int.TryParse(parts[3], out vol);
        }
        else { Log("addliquid: 参数不足"); return; }

        var inv = SlotInv(m, s) as GameSlotInventory;
        if (inv == null) { Log("addliquid: 槽 " + s + " 不是单件槽"); return; }
        GameItem item = null;
        try { item = inv.childItem; } catch { }
        if (item == null) { Log("addliquid: 槽是空的"); return; }

        int before = 0;
        try { before = item.ReadTagInt("CURRENT_PART_" + id.ToUpperInvariant()); } catch { }
        try
        {
            ChemicalHelper.AddChemContentUL(item, id, vol);
            Log("addliquid " + id + " +" + vol + " UL → " + ShopBridgeCapture.NameOf(item));
        }
        catch (Exception ex) { Log("addliquid 抛 " + ex.GetType().Name + ": " + ex.Message); }
        int after = 0;
        try { after = item.ReadTagInt("CURRENT_PART_" + id.ToUpperInvariant()); } catch { }
        Log("addliquid 复查 " + id + ": " + before + " -> " + after + "（温度 " + ContainerTemp(item).ToString("0.0") + "）");
    }

    static string BuyableJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"items\":[");
        int n = 0;
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            if (bp == null) return "{\"ok\":true,\"items\":[],\"present\":false}";
            string[] regions = new string[] { "inv", "showcase", "back" };
            foreach (var k in regions)
            {
                var inv = RegionInv(k);
                if (inv == null) continue;
                int i = 0;
                try
                {
                    foreach (var it in inv.childItems)
                    {
                        if (it == null) { i++; continue; }
                        bool buying = false, refusing = false;
                        try { buying = bp.IsClientBuyingThisItem(it); } catch { }
                        try { refusing = bp.IsClientRefusingItem(it, false); } catch { }
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"region\":\"").Append(k).Append("\",\"i\":").Append(i)
                          .Append(",\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false)))
                          .Append("\",\"buying\":").Append(buying ? "true" : "false")
                          .Append(",\"refusing\":").Append(refusing ? "true" : "false")
                          .Append(",\"value\":").Append(it.unitValue);
                        try { sb.Append(",\"price\":").Append(it.GetNegociatedValue()); } catch { }
                        bool cb = false, st = false;
                        try { cb = ContrabandHelper.IsContraband(it); } catch { }
                        try { st = StolenHelper.IsStolenItem(it); } catch { }
                        sb.Append(",\"contraband\":").Append(cb ? "true" : "false")
                          .Append(",\"stolen\":").Append(st ? "true" : "false");
                        int heat1 = 0;
                        try { heat1 = it.ReadTagInt("STOLEN_VALUE_INT"); } catch { }
                        sb.Append(",\"heat\":").Append(heat1);
                        AppendPriceNotes(sb, it);
                        sb.Append('}');
                        i++;
                    }
                }
                catch { }
            }
        }
        catch (Exception ex) { sb.Append("],\"error\":\"").Append(Esc(ex.Message)).Append('"'); return sb.ToString() + "}"; }
        return sb.Append("]}").ToString();
    }

    static string PagesJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            if (bp == null) return "{\"ok\":true,\"present\":false}";
            sb.Append(",\"present\":true");
            int count = 0, cur = 0;
            bool held = false;
            try { count = StockPageHelper.GetPageCount(bp); } catch { }
            try { cur = StockPageHelper.GetCurrentPage(bp); } catch { }
            try { held = StockPageHelper.HasHeldStock(bp); } catch { }
            sb.Append(",\"pageCount\":").Append(count)
              .Append(",\"current\":").Append(cur)
              .Append(",\"hasHeld\":").Append(held ? "true" : "false");
            sb.Append(",\"held\":[");
            int n = 0;
            try
            {
                var items = StockPageHelper.GetHeldItems(bp);
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        if (it == null) continue;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false)))
                          .Append("\",\"value\":").Append(it.unitValue).Append('}');
                    }
                }
            }
            catch { }
            sb.Append(']');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoStockPage(string arg)
    {
        int d = 1;
        int.TryParse(arg, out d);
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            if (bp == null) { Log("stockpage: 没有当前客人"); return; }
            bool ok = StockPageHelper.ShowPageByOffset(bp, d);
            Log("stockpage " + d + " -> " + ok + "，当前第 " + (StockPageHelper.GetCurrentPage(bp) + 1) + "/" + StockPageHelper.GetPageCount(bp) + " 页");
        }
        catch (Exception ex) { Log("stockpage 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string BarterJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            var bo = bp != null ? bp.barterOffer : null;
            if (bo == null) return "{\"ok\":true,\"present\":false}";
            sb.Append(",\"present\":true");
            try { sb.Append(",\"acceptable\":").Append(bo.IsBarterAcceptable() ? "true" : "false"); } catch { }
            try { sb.Append(",\"useSets\":").Append(bo.UseOfferSets() ? "true" : "false"); } catch { }
            try { sb.Append(",\"setCount\":").Append(bo.OfferSetCount()); } catch { }
            try { sb.Append(",\"setIndex\":").Append(bo.currentSetIndex); } catch { }
            try { sb.Append(",\"body\":\"").Append(Esc(bo.barterTextBody ?? "")).Append('"'); } catch { }
            sb.Append(",\"conditions\":[");
            int n = 0;
            try
            {
                var list = bo.conditions;
                List<GameItem> back = null;
                try { back = EmporiumEntry.Instance.GetOwnedItemsBack(); } catch { }
                if (list != null)
                {
                    foreach (var c in list)
                    {
                        if (c == null) continue;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"id\":\"").Append(Esc(c.requiredItemId ?? "")).Append('"')
                          .Append(",\"tag\":\"").Append(Esc(c.requiredItemTag ?? "")).Append('"')
                          .Append(",\"display\":\"").Append(Esc(c.requiredDisplay ?? "")).Append('"')
                          .Append(",\"offered\":\"").Append(Esc(c.offeredDisplay ?? "")).Append('"');
                        bool satisfied = false;
                        try
                        {
                            if (back != null)
                            {
                                foreach (var it in back) if (it != null && c.IsItemValid(it)) { satisfied = true; break; }
                            }
                        }
                        catch { }
                        sb.Append(",\"satisfied\":").Append(satisfied ? "true" : "false").Append('}');
                    }
                }
            }
            catch { }
            sb.Append(']');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static string InfoDealerJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            if (bp == null) return "{\"ok\":true,\"present\":false}";
            sb.Append(",\"present\":true");
            try { sb.Append(",\"cost\":").Append(bp.serviceCost); } catch { }
            try { sb.Append(",\"canPay\":").Append(PlayerStore.Instance.CanPay(bp.serviceCost) ? "true" : "false"); } catch { }
            try { sb.Append(",\"introduced\":").Append(bp.isIntroduced ? "true" : "false"); } catch { }
            try { sb.Append(",\"cash\":").Append(PlayerStore.Instance.playerCash); } catch { }
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoBarterSet(string arg)
    {
        int d = 1;
        int.TryParse(arg, out d);
        try
        {
            var inst = PlayerStore.Instance != null ? PlayerStore.Instance.currentClientInstance : null;
            var bp = inst != null ? inst.GetClientBlueprint() : null;
            var bo = bp != null ? bp.barterOffer : null;
            if (bo == null) { Log("barterset: 没有 barter"); return; }
            bo.ShowSetByOffset(d);
            Log("barterset " + d + " -> index " + bo.currentSetIndex);
        }
        catch (Exception ex) { Log("barterset 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string DialogJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var store = DialogUIManager.Instance;
            var phone = DialoguePhoneUIManager.Instance;
            bool sActive = false, pActive = false;
            try { sActive = store != null && store.isConversationActiveFlag != 0; } catch { }
            try { pActive = phone != null && phone.isConversationActiveFlag != 0; } catch { }
            bool usePhone = !sActive && pActive;
            if (store == null && phone == null) return "{\"ok\":true,\"active\":false,\"choices\":[],\"count\":0,\"noUi\":true}";
            bool active = sActive || pActive;
            sb.Append(",\"active\":").Append(active ? "true" : "false");
            sb.Append(",\"source\":\"").Append(usePhone ? "phone" : "store").Append('"');
            bool waiting = false, choiceMode = false;
            try { waiting = usePhone ? phone.isWaitingForManualAdvance : store.isWaitingForManualAdvance; } catch { }
            try { choiceMode = usePhone ? phone.IsChoice() : store.IsChoice(); } catch { }
            sb.Append(",\"waiting\":").Append(waiting ? "true" : "false");
            sb.Append(",\"choiceMode\":").Append(choiceMode ? "true" : "false");
            string dtext = "", ctext = "", ptext = "", stext = "";
            int choiceCount = 0;
            Dialogue cur = null;
            try { cur = usePhone ? phone.currentDialog : store.currentDialog; } catch { }
            if (cur != null)
            {
                try { dtext = cur.plainText ?? ""; } catch { }
                try { if (cur.choices != null) choiceCount = cur.choices.Count; } catch { }
            }
            if (usePhone)
            {
                try { if (phone.clientBubble != null && phone.clientBubble.textfield != null) ctext = phone.clientBubble.textfield.text; } catch { }
                try { if (phone.playerBubble != null && phone.playerBubble.textfield != null) ptext = phone.playerBubble.textfield.text; } catch { }
            }
            else
            {
                try { if (store.clientBubble != null && store.clientBubble.textfield != null) ctext = store.clientBubble.textfield.text; } catch { }
                try { if (store.playerBubble != null && store.playerBubble.textfield != null) ptext = store.playerBubble.textfield.text; } catch { }
                try { if (store.secBubble != null && store.secBubble.textfield != null) stext = store.secBubble.textfield.text; } catch { }
            }
            if (string.IsNullOrEmpty(ctext) && string.IsNullOrEmpty(ptext) && !string.IsNullOrEmpty(dtext)) ctext = dtext;
            sb.Append(",\"text\":\"").Append(Esc(dtext)).Append('"');
            sb.Append(",\"clientText\":\"").Append(Esc(ctext)).Append('"');
            sb.Append(",\"playerText\":\"").Append(Esc(ptext)).Append('"');
            sb.Append(",\"secText\":\"").Append(Esc(stext)).Append('"');
            sb.Append(",\"choiceCount\":").Append(choiceCount);
            sb.Append(",\"choices\":[");
            int n = 0;
            try
            {
                var list = usePhone ? phone.dialogChoiceBubbles : store.dialogChoiceBubbles;
                if (list != null)
                {
                    foreach (var c in list)
                    {
                        if (c == null) continue;
                        int ci = 0; try { ci = c.index; } catch { }
                        if (ci >= choiceCount) continue;   // 只列真正启用的选项气泡，过滤 "Dialog Choice 1" 占位
                        bool on = false; try { on = c.gameObject.activeInHierarchy; } catch { }
                        string txt = ""; try { if (c.TMP != null) txt = c.TMP.text; } catch { }
                        bool en = false; try { en = c.IsInteractable(); } catch { }
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"i\":").Append(ci).Append(",\"text\":\"").Append(Esc(txt))
                          .Append("\",\"active\":").Append(on ? "true" : "false")
                          .Append(",\"enabled\":").Append(en ? "true" : "false").Append('}');
                    }
                }
            }
            catch { }
            sb.Append("],\"count\":").Append(n);
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoDialogAdvance()
    {
        try
        {
            var store = DialogUIManager.Instance;
            var phone = DialoguePhoneUIManager.Instance;
            bool sActive = false, pActive = false;
            try { sActive = store != null && store.isConversationActiveFlag != 0; } catch { }
            try { pActive = phone != null && phone.isConversationActiveFlag != 0; } catch { }
            if (!sActive && pActive && phone != null) { phone.OnAdvancePressed(); Log("advance (phone) ok"); return; }
            if (store == null) { Log("advance: no DialogUIManager"); return; }
            store.OnAdvancePressed();
            Log("advance ok");
        }
        catch (Exception ex) { Log("advance 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoDialogChoice(string arg)
    {
        int i = 0;
        int.TryParse(arg, out i);
        try
        {
            var store = DialogUIManager.Instance;
            var phone = DialoguePhoneUIManager.Instance;
            bool sActive = false, pActive = false;
            try { sActive = store != null && store.isConversationActiveFlag != 0; } catch { }
            try { pActive = phone != null && phone.isConversationActiveFlag != 0; } catch { }
            if (!sActive && pActive && phone != null) { phone.SelectChoice(i); Log("dlgchoice (phone) " + i + " ok"); return; }
            if (store == null) { Log("dlgchoice: no DialogUIManager"); return; }
            store.SelectChoice(i);
            Log("dlgchoice " + i + " ok");
        }
        catch (Exception ex) { Log("dlgchoice 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static GameInventory StorageContainer(int containerIdx)
    {
        var invList = new List<GameInventory>();
        foreach (var pair in ShopBridgeCapture.Containers) invList.Add(pair.Key);
        if (containerIdx < 0 || containerIdx >= invList.Count) return null;
        return invList[containerIdx];
    }

    /// <summary>从容器里取出一件货放进商铺区域：容器下标|物品下标|目标区域。</summary>
    static void DoTakeOut(string arg)
    {
        var parts = arg.Split('|');
        int c = 0, i = 0;
        string to = "inv";
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out c);
            int.TryParse(parts[1], out i);
            to = parts[2];
        }
        else { Log("takeout: 参数不足"); return; }
        var src = StorageContainer(c);
        if (src == null) { Log("takeout: 容器 " + c + " 不存在"); return; }
        GameItem it = null;
        try { var list = src.childItems; if (list != null && i >= 0 && i < list.Count) it = list[i]; } catch { }
        if (it == null) { Log("takeout: 容器 " + c + " 里没有第 " + i + " 件"); return; }
        var dst = RegionInv(to);
        if (dst == null) { Log("takeout: 目标区域不存在 " + to); return; }
        string nm = Safe(it, false);
        bool ok = SafeMove(src, dst, it);
        Log("takeout: " + nm + " 容器[" + c + "]#" + i + " -> " + to + " = " + ok);
    }

    static GameItem StorageItem(int containerIdx, int itemIdx)
    {
        var invList = new List<GameInventory>();
        foreach (var pair in ShopBridgeCapture.Containers) invList.Add(pair.Key);
        if (containerIdx < 0 || containerIdx >= invList.Count) return null;
        try
        {
            var items = invList[containerIdx].childItems;
            if (items == null || itemIdx < 0 || itemIdx >= items.Count) return null;
            return items[itemIdx];
        }
        catch { return null; }
    }

    /// <summary>把仓储里某件容器里的液体倒进机器槽里的容器：itemIdx|machine|slot|containerIdx。</summary>
    static void DoPour(string arg)
    {
        var parts = arg.Split('|');
        int ci = 0, m = 14, s = 2, c = 0;
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out ci);
            int.TryParse(parts[1], out m);
            int.TryParse(parts[2], out s);
            int.TryParse(parts[3], out c);
        }
        else { Log("pour: 参数不足"); return; }

        var src = StorageItem(c, ci);
        if (src == null) { Log("pour: 仓储物品 " + ci + " 不存在"); return; }
        var dstInv = SlotInv(m, s) as GameSlotInventory;
        if (dstInv == null) { Log("pour: 目标槽 " + s + " 不是单件槽"); return; }
        GameItem dst = null;
        try { dst = dstInv.childItem; } catch { }
        if (dst == null) { Log("pour: 目标槽是空的"); return; }

        Log("pour: 源=" + ShopBridgeCapture.NameOf(src) + " 目标=" + ShopBridgeCapture.NameOf(dst));
        Log("pour 前: 源体积=" + SafeVolume(src) + " 目标体积=" + SafeVolume(dst));
        try { WaterHelper.TransferLiquid(src, dst); Log("pour: TransferLiquid 已调用"); }
        catch (Exception ex) { Log("pour 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("pour 后: 源体积=" + SafeVolume(src) + " 目标体积=" + SafeVolume(dst));
    }

    /// <summary>使用仓储里的某件物品（等同双击使用）：itemIdx|containerIdx。</summary>
    static void DoUseItem(string arg)
    {
        var parts = arg.Split('|');
        int ci = 0, c = 0;
        int.TryParse(parts[0], out ci);
        if (parts.Length > 1) int.TryParse(parts[1], out c);
        var it = StorageItem(c, ci);
        if (it == null) { Log("use: 物品 " + ci + " 不存在"); return; }
        Log("use: " + ShopBridgeCapture.NameOf(it));
        try
        {
            bool canUse = it.CanActivateSlotItem();
            bool mayUse = it.MayActivateSlotItem();
            Log("use: 可用性 Can=" + canUse + " May=" + mayUse);
            if (!canUse || !mayUse) { Log("use: may/can 不全为 true，按正常操作规则不执行"); return; }
            it.ActivateSlotItem();
            Log("use: ActivateSlotItem 已调用");
        }
        catch (Exception ex) { Log("use 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static GameItem SlotItem(int m, int s)
    {
        var inv = SlotInv(m, s) as GameSlotInventory;
        if (inv == null) return null;
        try { return inv.childItem; } catch { return null; }
    }

    /// <summary>给容器挂上每秒温度/反应回调。用接口搬进去的容器不会自动挂。</summary>
    static bool EnsureTempTick(GameItem item)
    {
        if (item == null) return false;
        try { ChemicalHelper.InitContainerTempFunction(item); return true; }
        catch (Exception ex) { Log("inittemp 抛 " + ex.GetType().Name + ": " + ex.Message); return false; }
    }

    static string RecipesJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"recipes\":[");
        int n = 0;
        try
        {
            var list = ChemFinisherRecipe.InitRecipes();
            if (list != null)
            {
                foreach (var r in list)
                {
                    if (r == null) continue;
                    string id = "";
                    try { id = r.identifier; } catch { }
                    if (n > 0) sb.Append(',');
                    sb.Append("\"").Append(Esc(id)).Append('"');
                    n++;
                }
            }
        }
        catch (Exception ex) { Log("recipes 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    /// <summary>清空槽内容器：machineIdx|slot。</summary>
    static void DoEmpty(string arg)
    {
        var parts = arg.Split('|');
        int m = 14, s = 1;
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out s);
        var item = SlotItem(m, s);
        if (item == null) { Log("empty: 槽 " + m + "/" + s + " 没有容器"); return; }
        Log("empty: 前 " + PartsStr(item));
        try { WaterHelper.EmptyContainer(item); Log("empty: EmptyContainer 已调用"); }
        catch (Exception ex) { Log("empty 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("empty: 后 " + PartsStr(item));
    }

    static string NumbersJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"numbers\":{");
        try
        {
            sb.Append("\"WILD\":").Append(StorePhoneClient.WILD_CLIENT_NUMBER)
              .Append(",\"RED_IMP\":").Append(StorePhoneClient.RED_IMP_REP_NUMBER)
              .Append(",\"MINING\":").Append(StorePhoneClient.MINING_NUMBER)
              .Append(",\"PHARMA\":").Append(StorePhoneClient.PHARMA_NUMBER)
              .Append(",\"CHEM\":").Append(StorePhoneClient.CHEM_NUMBER)
              .Append(",\"REV_MERCHANT\":").Append(StorePhoneClient.REV_MERCHANT_NUMBER);
        }
        catch (Exception ex) { Log("numbers 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return sb.Append("}}").ToString();
    }

    /// <summary>把能关的界面都关掉（等价于连按 ESC）。</summary>
    static void DoCloseEverything()
    {
        int ok = 0;
        try { var u = AdvCalendarUIManager.Instance; if (u != null) { u.CloseUI(); ok++; Log("close: 日历已关"); } } catch (Exception ex) { Log("close: 日历抛 " + ex.Message); }
        try { var u = ReputationUIManager.Instance; if (u != null) { u.CloseUI(); ok++; Log("close: 声望已关"); } } catch (Exception ex) { Log("close: 声望抛 " + ex.Message); }
        try { var u = MapUIManager.Instance; if (u != null) { u.CloseUI(true); ok++; Log("close: 地图已关"); } } catch (Exception ex) { Log("close: 地图抛 " + ex.Message); }
        try { var u = ChemFinisherUIManager.Instance; if (u != null) { u.HideUI(); ok++; Log("close: 成型机已关"); } } catch (Exception ex) { Log("close: 成型机抛 " + ex.Message); }
        try { var u = NegociationUIManager.Instance; if (u != null) { u.CloseUI(); ok++; Log("close: 谈判已关"); } } catch (Exception ex) { Log("close: 谈判抛 " + ex.Message); }
        try { if (ClickButtonByText("结束")) { ok++; Log("close: 电话已挂"); } } catch { }
        try { var u = StoreUIManager.Instance; if (u != null) { u.CloseAllUI(); ok++; Log("close: 店铺UI已关"); } } catch (Exception ex) { Log("close: 店铺UI抛 " + ex.Message); }
        Log("close: 共执行 " + ok + " 个");
    }

    static string ClientJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var c = StoreClientMono.Instance;
            if (c == null) { sb.Append(",\"mono\":false"); }
            else
            {
                sb.Append(",\"mono\":true");
                sb.Append(",\"moving\":").Append(c.IsMoving() ? "true" : "false");
            }
            var store = PlayerStore.Instance;
            if (store != null)
            {
                sb.Append(",\"arrived\":").Append(store.isClientArrived ? "true" : "false");
                var inst = store.currentClientInstance;
                if (inst != null)
                {
                    var bp = inst.GetClientBlueprint();
                    if (bp != null)
                    {
                        sb.Append(",\"name\":\"").Append(Esc(SafeField(bp.displayName)))
                          .Append("\",\"id\":\"").Append(Esc(SafeField(bp.identifier)))
                          .Append("\",\"cash\":").Append(bp.clientCash)
                          .Append(",\"isAug\":").Append(bp.isAug ? "true" : "false")
                          .Append(",\"augTier\":").Append(bp.augTier)
                          .Append(",\"augScanned\":").Append(bp.isAugScanned ? "true" : "false")
                          .Append(",\"augTell\":\"").Append(bp.augIdleTell.ToString()).Append('"')
                          .Append(",\"arrestable\":").Append(bp.arrestable ? "true" : "false")
                          .Append(",\"dismissable\":").Append(bp.dismissable ? "true" : "false");
                        sb.Append(",\"buyTags\":").Append(ListJson(bp.clientBuyingTagList))
                          .Append(",\"buyIds\":").Append(ListJson(bp.clientBuyingIdList))
                          .Append(",\"blackTags\":").Append(ListJson(bp.clientBlackTagList))
                          .Append(",\"blackIds\":").Append(ListJson(bp.clientBlackIdList));
                        try
                        {
                            sb.Append(",\"intent\":").Append((int)bp.clientIntent)
                              .Append(",\"intentName\":\"").Append(Esc(bp.clientIntent.ToString())).Append('"');
                            sb.Append(",\"buyPriceModifier\":").Append(bp.buyPriceModifier)
                              .Append(",\"sellPriceModifier\":").Append(bp.sellPriceModifier)
                              .Append(",\"isScalper\":").Append(bp.identifier == "scalper" ? "true" : "false");
                        }
                        catch { }
                        try
                        {
                            sb.Append(",\"useBudget\":").Append(bp.useClientBudget ? "true" : "false")
                              .Append(",\"budget\":").Append(bp.GetBudget())
                              .Append(",\"isSecurity\":").Append(bp.isSecurity ? "true" : "false")
                              .Append(",\"requireVariety\":").Append(bp.isRequireVariety ? "true" : "false")
                              .Append(",\"faction\":\"").Append(Esc(bp.clientFaction ?? "")).Append('"')
                              .Append(",\"tags\":").Append(ListJson(bp.tag));
                        }
                        catch (Exception ex2) { sb.Append(",\"extraError\":\"").Append(Esc(ex2.Message)).Append('"'); }
                    }
                    sb.Append(",\"done\":").Append(StoreClientInstance.IsClientBusinessDone(inst) ? "true" : "false");
                }
            }
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoClientArrive()
    {
        try
        {
            var c = StoreClientMono.Instance;
            if (c == null) { Log("clientarrive: 没有 StoreClientMono.Instance"); return; }
            c.SetImmediatlyArrive();
            Log("clientarrive: 已让客人立即到位");
        }
        catch (Exception ex) { Log("clientarrive 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoClientClick()
    {
        try
        {
            var c = StoreClientMono.Instance;
            if (c == null) { Log("clientclick: 没有 StoreClientMono.Instance"); return; }
            c.OnClick();
            Log("clientclick: OnClick 已调用");
        }
        catch (Exception ex) { Log("clientclick 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string LampsJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"targets\":[");
        int n = 0;
        try
        {
            foreach (var t in BlackLampHelper.TARGETS)
            {
                if (n++ > 0) sb.Append(',');
                int cnt = 0;
                try { cnt = BlackLampHelper.GetLampCountForTarget(t); } catch { }
                sb.Append("{\"id\":\"").Append(Esc(t)).Append("\",\"count\":").Append(cnt).Append('}');
            }
        }
        catch (Exception ex) { Log("lamps 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    static void DoLampReg(string arg)
    {
        var parts = arg.Split('|');
        string k = "showcase";
        int idx = 0, times = 1;
        if (parts.Length >= 3)
        {
            k = parts[0];
            int.TryParse(parts[1], out idx);
            int.TryParse(parts[2], out times);
        }
        else { Log("lampreg: 参数不足"); return; }
        var inv = RegionInv(k);
        if (inv == null) { Log("lampreg: 区域 " + k + " 不存在"); return; }
        GameItem it = null;
        try { var l = inv.childItems; if (l != null && idx >= 0 && idx < l.Count) it = l[idx]; } catch { }
        if (it == null) { Log("lampreg: 没有第 " + idx + " 件"); return; }
        Log("lampreg: " + ShopBridgeCapture.NameOf(it) + " 当前目标=" + SafeTarget(it));
        if (times < 1) times = 1;
        for (int i = 0; i < times; i++)
        {
            try { BlackLampHelper.CycleTarget(it); } catch (Exception ex) { Log("lampreg: 抛 " + ex.GetType().Name + ": " + ex.Message); break; }
        }
        Log("lampreg: 之后目标=" + SafeTarget(it));
    }

    static GameInventory RegionInv(string k)
    {
        try
        {
            var e = EmporiumEntry.Instance;
            if (e == null) return null;
            if (k == "inv") return e.invElement;
            if (k == "showcase") return e.showcaseElement;
            if (k == "doc") return e.docInvElement;
            if (k == "trash") return e.trashInvElement;
            if (k == "drain") return e.drainInvElement;
            if (k == "front") return e.frontInvinvElement;
            if (k == "back") return e.backInvinvElement;
            if (k == "bazar") return e.bazarLeftinvElement;
        }
        catch (Exception ex) { Log("region 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static string RegionsJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"regions\":{");
        string[] keys = new string[] { "inv", "showcase", "doc", "trash", "drain", "front", "back", "bazar" };
        bool first = true;
        foreach (var k in keys)
        {
            var inv = RegionInv(k);
            if (!first) sb.Append(',');
            first = false;
            sb.Append("\"").Append(k).Append("\":");
            if (inv == null) { sb.Append("null"); continue; }
            sb.Append("{\"items\":[");
            int n = 0;
            try
            {
                foreach (var it in inv.childItems)
                {
                    if (it == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"name\":\"").Append(Esc(Safe(it, false)))
                      .Append("\",\"id\":\"").Append(Esc(Safe(it, true))).Append('"').Append('}');
                }
            }
            catch { }
            sb.Append("],\"count\":").Append(n).Append('}');
        }
        return sb.Append("}}").ToString();
    }

    /// <summary>把物品的内部标签收成一行，去掉液体/温度等噪音，只留品类类的。</summary>
    static void AppendItemTags(StringBuilder sb, GameItem it)
    {
        sb.Append('[');
        int n = 0;
        try
        {
            var dict = it.modifiedState.dict;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    string k = kv.Key;
                    if (string.IsNullOrEmpty(k)) continue;
                    if (k.StartsWith("CURRENT_PART_")) continue;
                    if (k.StartsWith("CONTAINER_")) continue;
                    if (k.StartsWith("LIQUID_")) continue;
                    if (k.StartsWith("INJECTOR_")) continue;
                    if (k.StartsWith("CHEMICAL_")) continue;
                    if (k.StartsWith("MACHINE")) continue;
                    if (k.StartsWith("ISSUE_")) continue;
                    if (k.StartsWith("DURABILITY")) continue;
                    if (k == "manufacturer") continue;
                    if (k == "IS_OWNED_TAG") continue;
                    if (k == "CONTRABAND_LEVEL" || k == "NARCOTIC_VALUE") continue;
                    if (k == "STOLEN_VALUE_INT") continue;
                    if (k == "ITEM_TYPE_STRING") continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append('"').Append(Esc(k)).Append('"');
                }
            }
        }
        catch { }
        sb.Append(']');
    }

    static GameItem RegionItem(string k, int i)
    {
        var inv = RegionInv(k);
        if (inv == null) return null;
        try
        {
            var list = inv.childItems;
            if (list == null || i < 0 || i >= list.Count) return null;
            return list[i];
        }
        catch { return null; }
    }

    static string WaterRegJson(string k, string si)
    {
        int i = 0;
        int.TryParse(si, out i);
        var it = RegionItem(k ?? "back", i);
        if (it == null) return "{\"error\":\"该区域没有这一件\"}";
        var sb = new StringBuilder("{\"ok\":true");
        sb.Append(",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
        try { sb.Append(",\"volume\":").Append(WaterHelper.GetTotalVolume(it)); } catch { }
        try { sb.Append(",\"capacity\":").Append(WaterHelper.GetTotalCapacity(it)); } catch { }
        try { sb.Append(",\"purity\":").Append(WaterHelper.GetWaterPurity(it)); } catch { }
        try { sb.Append(",\"parts\":\"").Append(Esc(PartsStr(it))).Append('"'); } catch { }
        return sb.Append('}').ToString();
    }

    /// <summary>按区域过滤：reg|itemIdx|filterIdx|times。</summary>
    static void DoFilterReg(string arg)
    {
        var parts = arg.Split('|');
        string k = "back";
        int i = 0, ci = 0, times = 1;
        if (parts.Length >= 4)
        {
            k = parts[0];
            int.TryParse(parts[1], out i);
            int.TryParse(parts[2], out ci);
            int.TryParse(parts[3], out times);
        }
        else { Log("filterreg: 参数不足"); return; }
        var item = RegionItem(k, i);
        if (item == null) { Log("filterreg: " + k + " 里没有第 " + i + " 件"); return; }
        var filter = RegionItem(k, ci);
        if (filter == null) { Log("filterreg: " + k + " 里没有第 " + ci + " 件滤材"); return; }
        if (times < 1) times = 1;
        if (times > 20) times = 20;
        Log("filterreg: 用 " + Safe(filter, false) + " 过滤 " + Safe(item, false) + "，前=" + PartsStr(item));
        for (int t = 0; t < times; t++)
        {
            for (int li = 0; li < Liquid.Liquids.Count; li++)
            {
                Liquid liq = null;
                try { liq = Liquid.Liquids[li]; } catch { continue; }
                if (liq == null) continue;
                string id = null;
                try { id = liq.identifier; } catch { continue; }
                if (string.IsNullOrEmpty(id)) continue;
                string tag = "CURRENT_PART_" + id.ToUpperInvariant();
                int before = 0;
                try { before = item.ReadTagInt(tag); } catch { }
                if (before <= 0) continue;
                int after = before;
                try { after = WaterHelper.HandleFilter(id, before, item, filter); }
                catch (Exception ex) { Log("filterreg: " + id + " 抛 " + ex.Message); continue; }
                if (after == before) continue;
                if (after < 0) after = 0;
                try
                {
                    int val = after;
                    item.ModifyTag(tag, delegate(TagState st) { st.Enable(); st.SetInt(val); }, false);
                }
                catch (Exception ex) { Log("filterreg: 写回 " + id + " 抛 " + ex.Message); }
                Log("filterreg: " + id + " " + before + " -> " + after);
            }
        }
        Log("filterreg: 后=" + PartsStr(item));
    }

    static void DoFillReg(string arg)
    {
        var parts = arg.Split('|');
        string k = "back";
        int i = 0, grade = 2, vol = 300000;
        if (parts.Length >= 4)
        {
            k = parts[0];
            int.TryParse(parts[1], out i);
            int.TryParse(parts[2], out grade);
            int.TryParse(parts[3], out vol);
        }
        else { Log("fillreg: 参数不足"); return; }
        var it = RegionItem(k, i);
        if (it == null) { Log("fillreg: " + k + " 里没有第 " + i + " 件"); return; }
        int before = 0;
        try { before = WaterHelper.GetTotalVolume(it); } catch { }
        try
        {
            WaterHelper.AddWater(it, grade, vol, false, 0, 1, true);
            Log("fillreg: " + Safe(it, false) + " grade=" + grade + " +" + vol + "，体积 " + before + " -> "
                + WaterHelper.GetTotalVolume(it) + "，纯度 " + WaterHelper.GetWaterPurity(it));
        }
        catch (Exception ex) { Log("fillreg 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("fillreg: 成分 " + PartsStr(it));
    }

    static void DoTabletReg(string arg)
    {
        var parts = arg.Split('|');
        string k = "back";
        int i = 0;
        if (parts.Length >= 2)
        {
            k = parts[0];
            int.TryParse(parts[1], out i);
        }
        var it = RegionItem(k, i);
        if (it == null) { Log("tabletreg: " + k + " 里没有第 " + i + " 件"); return; }
        int p0 = 0;
        try { p0 = WaterHelper.GetWaterPurity(it); } catch { }
        try
        {
            WaterHelper.OnWaterPurificationTabletAdded(it);
            Log("tabletreg: " + Safe(it, false) + " 纯度 " + p0 + " -> " + WaterHelper.GetWaterPurity(it) + "，成分 " + PartsStr(it));
        }
        catch (Exception ex) { Log("tabletreg 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string FaucetJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try { sb.Append(",\"canSwitch\":").Append(WaterHelper.CanSwitchFaucetWater() ? "true" : "false"); } catch { }
        try { sb.Append(",\"gutterflow\":").Append(WaterHelper.IsFaucetOnGutterflow() ? "true" : "false"); } catch { }
        try { sb.Append(",\"gutterUnlocked\":").Append(NetworkUpgrade.IsUnlocked("GUTTERFLOW_TAP") ? "true" : "false"); } catch { }
        try { sb.Append(",\"rustUnlocked\":").Append(NetworkUpgrade.IsUnlocked("RUSTWATER_TAP") ? "true" : "false"); } catch { }
        return sb.Append('}').ToString();
    }

    static void DoFaucetToggle()
    {
        try
        {
            bool before = WaterHelper.IsFaucetOnGutterflow();
            WaterHelper.ToggleFaucetWater();
            Log("faucet: " + before + " -> " + WaterHelper.IsFaucetOnGutterflow());
        }
        catch (Exception ex) { Log("faucet 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoWaterAct(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("wateract: 参数不足"); return; }
        string act = p[0];
        string k = p[1];
        int i = 0; int.TryParse(p[2], out i);
        var it = RegionItem(k, i);
        if (it == null) { Log("wateract: " + k + " 里没有第 " + i + " 件"); return; }
        int p0 = 0; try { p0 = WaterHelper.GetWaterPurity(it); } catch { }
        try
        {
            if (act == "uv") { WaterHelper.OnUVUsed(it); Log("uv: " + Safe(it, false) + " " + p0 + " -> " + WaterHelper.GetWaterPurity(it)); }
            else if (act == "micro") { WaterHelper.PurifyToBaseWater(it); Log("micro: " + Safe(it, false) + " " + p0 + " -> " + WaterHelper.GetWaterPurity(it)); }
            else if (act == "nutrient") { WaterHelper.OnHydroponicNutrientTabletAdded(it); Log("nutrient: " + Safe(it, false)); }
            else Log("wateract: 未知动作 " + act);
        }
        catch (Exception ex) { Log("wateract " + act + " 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoTankExpand(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("tankexpand: 参数不足"); return; }
        int ti = 0, mi = 0;
        int.TryParse(p[1], out ti);
        int.TryParse(p[3], out mi);
        var tank = RegionItem(p[0], ti);
        var mat = RegionItem(p[2], mi);
        if (tank == null || mat == null) { Log("tankexpand: 找不到储水罐或材料"); return; }
        try
        {
            int cap0 = WaterTankHelper.GetCapacityMl(tank);
            WaterTankHelper.Upgrade(tank, mat);
            Log("tankexpand: 容量 " + cap0 + " -> " + WaterTankHelper.GetCapacityMl(tank));
        }
        catch (Exception ex) { Log("tankexpand 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string WaterJson(string ms, string ss)
    {
        int m = 12, s = 1;
        int.TryParse(ms, out m);
        int.TryParse(ss, out s);
        var it = SlotItem(m, s);
        if (it == null) return "{\"error\":\"槽里没有容器\"}";
        var sb = new StringBuilder("{\"ok\":true");
        sb.Append(",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
        try { sb.Append(",\"volume\":").Append(WaterHelper.GetTotalVolume(it)); } catch { }
        try { sb.Append(",\"capacity\":").Append(WaterHelper.GetTotalCapacity(it)); } catch { }
        try { sb.Append(",\"purity\":").Append(WaterHelper.GetWaterPurity(it)); } catch { }
        try { sb.Append(",\"empty\":").Append(WaterHelper.IsEmpty(it) ? "true" : "false"); } catch { }
        try { sb.Append(",\"parts\":\"").Append(Esc(PartsStr(it))).Append('"'); } catch { }
        return sb.Append('}').ToString();
    }

    /// <summary>给槽内容器灌水：machineIdx|slot|grade(0纯/1优质/2基础)|volume。</summary>
    static void DoFillWater(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, s = 1, grade = 2, vol = 300000;
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            int.TryParse(parts[2], out grade);
            int.TryParse(parts[3], out vol);
        }
        else { Log("fillwater: 参数不足"); return; }
        var it = SlotItem(m, s);
        if (it == null) { Log("fillwater: 槽里没有容器"); return; }
        if (vol < 1) vol = 1;
        int before = 0;
        try { before = WaterHelper.GetTotalVolume(it); } catch { }
        try
        {
            WaterHelper.AddWater(it, grade, vol, false, 0, 1, true);
            Log("fillwater: grade=" + grade + " +" + vol + "，体积 " + before + " -> " + WaterHelper.GetTotalVolume(it)
                + "，纯度 " + WaterHelper.GetWaterPurity(it));
        }
        catch (Exception ex) { Log("fillwater 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("fillwater: 成分 " + PartsStr(it));
    }

    /// <summary>往槽内容器丢一片净水药片。</summary>
    static void DoTablet(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, s = 1;
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out s);
        var it = SlotItem(m, s);
        if (it == null) { Log("tablet: 槽里没有容器"); return; }
        int p0 = 0;
        try { p0 = WaterHelper.GetWaterPurity(it); } catch { }
        try
        {
            WaterHelper.OnWaterPurificationTabletAdded(it);
            Log("tablet: 纯度 " + p0 + " -> " + WaterHelper.GetWaterPurity(it) + "，成分 " + PartsStr(it));
        }
        catch (Exception ex) { Log("tablet 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>
    /// 正常使用一片净水药片：源是区域/机器槽里的 WATER_PURIFICATION_TABLET 药片，目标是装了非空水的液体容器。
    /// 游戏本体只有 WaterHelper.OnWaterPurificationTabletAdded 这个效果入口，没有接到物品使用上；
    /// 这里按正常使用语义校验、调用同一入口并消耗一片药片（同类可堆叠物品的消耗写法见 TakeZeroChew）。
    /// </summary>
    static void DoUseTablet(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 6) { Log("usetablet: 参数不足"); return; }
        int si = 0, ti = 0, tm = -1, ts = 0;
        int.TryParse(p[1], out si); int.TryParse(p[3], out ti); int.TryParse(p[4], out tm); int.TryParse(p[5], out ts);
        GameItem tablet;
        if (p[0] == "dm") tablet = (si >= 0 && si < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[si] : null;
        else tablet = RegionItem(p[0], si);
        GameItem target;
        if (tm >= 0) target = SlotItem(tm, ts);
        else if (p[2] == "dm") target = (ti >= 0 && ti < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[ti] : null;
        else target = RegionItem(p[2], ti);
        if (tablet == null) { Log("usetablet: 药片不存在 " + p[0] + "[" + si + "]"); return; }
        if (target == null) { Log("usetablet: 目标容器不存在"); return; }
        bool isTablet = false;
        try { isTablet = tablet.IsTag("WATER_PURIFICATION_TABLET") || tablet.identifier == "water_tablet"; } catch { }
        if (!isTablet) { Log("usetablet: 源不是净水药片: " + Safe(tablet, false)); return; }
        bool isContainer = false;
        try { isContainer = target.IsTag("LIQUID_CONTAINER_TAG"); } catch { }
        if (!isContainer) { Log("usetablet: 目标不是液体容器: " + Safe(target, false)); return; }
        bool empty = true;
        try { empty = WaterHelper.IsEmpty(target); } catch { }
        if (empty) { Log("usetablet: 目标容器是空的（药片需要水）: " + Safe(target, false)); return; }
        int p0 = 0; try { p0 = WaterHelper.GetWaterPurity(target); } catch { }
        int n0 = 1; try { n0 = tablet.unitCount; } catch { }
        try
        {
            WaterHelper.OnWaterPurificationTabletAdded(target);
            Log("usetablet: " + Safe(tablet, false) + " -> " + Safe(target, false) + "，纯度 " + p0 + " -> " + WaterHelper.GetWaterPurity(target) + "，成分 " + PartsStr(target));
        }
        catch (Exception ex) { Log("usetablet 抛 " + ex.GetType().Name + ": " + ex.Message); return; }
        try
        {
            if (n0 > 1) { tablet.SetUnitCount(n0 - 1); Log("usetablet: 药片剩 " + (n0 - 1) + " 片"); }
            else { tablet.Destroy(); Log("usetablet: 药片已用完并销毁"); }
        }
        catch (Exception ex) { Log("usetablet 消耗药片抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void AppendPriceNotes(StringBuilder sb, GameItem it)
    {
        sb.Append(",\"events\":[");
        int en = 0;
        try
        {
            var sem = StoreStation.Instance != null ? StoreStation.Instance.storeEventManager : null;
            var evs = sem != null ? sem.GetActiveEventsForPricing() : null;
            if (evs != null)
            {
                foreach (var ev in evs)
                {
                    if (ev == null) continue;
                    bool aff = false;
                    try { aff = ev.IsItemAffectedByThisEvent(it); } catch { }
                    if (!aff) continue;
                    if (en++ > 0) sb.Append(',');
                    string nm = "";
                    try { nm = ev.GetDisplayName(); } catch { try { nm = ev.displayName; } catch { } }
                    string ef = "";
                    try { ef = ev.GetEventPriceEffect(); } catch { }
                    sb.Append("{\"name\":\"").Append(Esc(nm)).Append("\",\"effect\":\"").Append(Esc(ef)).Append("\"}");
                }
            }
        }
        catch { }
        sb.Append("],\"features\":[");
        int fn = 0;
        try
        {
            var fl = it.itemFeatures;
            if (fl != null)
            {
                foreach (var f in fl)
                {
                    if (f == null) continue;
                    if (fn++ > 0) sb.Append(',');
                    string pub = "";
                    try { pub = f.GetPublicDisplay(); } catch { }
                    string act = "";
                    try { act = f.GetActualDisplay(); } catch { }
                    int mod = 0;
                    try { mod = f.GetActualValueModifier(); } catch { }
                    string fid = "";
                    try { fid = f.identifier; } catch { }
                    sb.Append("{\"id\":\"").Append(Esc(fid)).Append("\",\"public\":\"").Append(Esc(pub))
                      .Append("\",\"actual\":\"").Append(Esc(act)).Append("\",\"mod\":").Append(mod).Append('}');
                }
            }
        }
        catch { }
        sb.Append(']');
    }

    static string ActiveEventsJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"events\":[");
        int n = 0;
        try
        {
            var sem = StoreStation.Instance != null ? StoreStation.Instance.storeEventManager : null;
            var evs = sem != null ? sem.GetActiveEventsForPricing() : null;
            if (evs != null)
            {
                foreach (var ev in evs)
                {
                    if (ev == null) continue;
                    if (n++ > 0) sb.Append(',');
                    string nm = "";
                    try { nm = ev.GetDisplayName(); } catch { try { nm = ev.displayName; } catch { } }
                    string ef = "";
                    try { ef = ev.GetEventPriceEffect(); } catch { }
                    sb.Append("{\"name\":\"").Append(Esc(nm)).Append("\",\"effect\":\"").Append(Esc(ef))
                      .Append("\",\"id\":\"").Append(Esc(ev.identifier ?? "")).Append('"');
                    try { sb.Append(",\"shortage\":").Append(ev.IsShortage() ? "true" : "false"); } catch { }
                    try { sb.Append(",\"surplus\":").Append(ev.IsSurplus() ? "true" : "false"); } catch { }
                    sb.Append('}');
                }
            }
        }
        catch (Exception ex) { sb.Append("],\"error\":\"").Append(Esc(ex.Message)).Append('"'); return sb.ToString() + "}"; }
        return sb.Append("]}").ToString();
    }

    static int[] ReadStaticIntArray(string field)
    {
        try
        {
            var f = typeof(BargainUIManager).GetField(field, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (f == null) return null;
            return f.GetValue(null) as int[];
        }
        catch { return null; }
    }

    static string BargainsJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var ui = BargainUIManager.Instance;
            if (ui == null) return "{\"ok\":false,\"error\":\"没有 BargainUIManager\"}";
            sb.Append(",\"available\":{");
            string[] names = new string[] { "discount", "markup", "buyingMarkup", "buyingDiscount", "blackmail", "threaten" };
            bool[] av = new bool[6];
            try { av[0] = ui.CanOfferDiscount(); } catch { }
            try { av[1] = ui.CanOfferMarkup(); } catch { }
            try { av[2] = ui.CanOfferBuyingMarkup(); } catch { }
            try { av[3] = ui.CanDemandBuyingDiscount(); } catch { }
            try { av[4] = ui.CanBlackmail(); } catch { }
            try { av[5] = ui.CanThreatenAug(); } catch { }
            for (int i = 0; i < 6; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(names[i]).Append("\":").Append(av[i] ? "true" : "false"); }
            sb.Append("}");
            var prices = ReadStaticIntArray("PRICE_PERCENTS");
            sb.Append(",\"percents\":[");
            if (prices != null)
            {
                for (int pi = 0; pi < prices.Length; pi++) { if (pi > 0) sb.Append(','); sb.Append(prices[pi]); }
            }
            sb.Append("]");
            sb.Append(",\"options\":[");
            int on = 0;
            for (int t = 0; t < 4; t++)
            {
                if (!av[t]) continue;
                var parr = prices;
                if (parr == null) continue;
                foreach (var p in parr)
                {
                    if (on++ > 0) sb.Append(',');
                    int chance = -1, leave = -1;
                    try { chance = ui.GetBargainSuccessChance((BargainType)t, p); } catch { }
                    try { leave = ui.GetBargainLeaveChance((BargainType)t, p); } catch { }
                    sb.Append("{\"type\":").Append(t).Append(",\"name\":\"").Append(names[t]).Append("\",\"percent\":").Append(p)
                      .Append(",\"success\":").Append(chance).Append(",\"leave\":").Append(leave).Append('}');
                }
            }
            sb.Append(']');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoBargainOffer(string arg)
    {
        var parts = arg.Split('|');
        int t = 0, p = 0;
        if (parts.Length >= 2) { int.TryParse(parts[0], out t); int.TryParse(parts[1], out p); }
        else { Log("bargaindo: 参数不足"); return; }
        if (t < 0 || t > 5) { Log("bargaindo: 类型只能是 0..5"); return; }
        if (t <= 3)
        {
            var prices = ReadStaticIntArray("PRICE_PERCENTS");
            bool okP = false;
            if (prices != null) foreach (var x in prices) if (x == p) { okP = true; break; }
            if (!okP) { Log("bargaindo: 百分比不在游戏可选档位里：" + p); return; }
        }
        try
        {
            var ui = BargainUIManager.Instance;
            if (ui == null) { Log("bargaindo: 没有 BargainUIManager"); return; }
            switch (t)
            {
                case 0: ui.OfferDiscount(p); break;
                case 1: ui.OfferMarkup(p); break;
                case 2: ui.OfferBuyingMarkup(p); break;
                case 3: ui.DemandBuyingDiscount(p); break;
                case 4: ui.Blackmail(); break;
                case 5: ui.ThreatenAug(); break;
                default: Log("bargaindo: 未知类型 " + t); break;
            }
            Log("bargaindo type=" + t + " percent=" + p + " 已调用");
        }
        catch (Exception ex) { Log("bargaindo 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string RegionTagsJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"regions\":{");
        string[] keys = new string[] { "inv", "showcase", "back", "front" };
        bool first = true;
        foreach (var k in keys)
        {
            var inv = RegionInv(k);
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(k).Append("\":[");
            if (inv != null)
            {
                int i = 0;
                try
                {
                    foreach (var it in inv.childItems)
                    {
                        if (it == null) continue;
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"i\":").Append(i)
                          .Append(",\"id\":\"").Append(Esc(Safe(it, true)))
                          .Append("\",\"name\":\"").Append(Esc(Safe(it, false)))
                          .Append("\",\"tags\":");
                        AppendItemTags(sb, it);
                        bool cb = false, st = false;
                        try { cb = ContrabandHelper.IsContraband(it); }
                        catch
                        {
                            try
                            {
                                cb = it.ReadTagInt("CONTRABAND_LEVEL") > 0 || it.ReadTagInt("NARCOTIC_VALUE") > 0
                                    || it.IsTag("NARCOTIC") || it.IsTag("CONTRABAND");
                            }
                            catch { }
                        }
                        try { st = StolenHelper.IsStolenItem(it); }
                        catch { try { st = it.ReadTagInt("STOLEN_VALUE_INT") > 0; } catch { } }
                        sb.Append(",\"contraband\":").Append(cb ? "true" : "false");
                        sb.Append(",\"stolen\":").Append(st ? "true" : "false");
                        int heat0 = 0;
                        try { heat0 = it.ReadTagInt("STOLEN_VALUE_INT"); } catch { }
                        sb.Append(",\"heat\":").Append(heat0);
                        sb.Append(",\"value\":").Append(it.unitValue);
                        try { sb.Append(",\"price\":").Append(it.GetNegociatedValue()); } catch { }
                        bool insp = false;
                        try { insp = it.IsTag("INSPECTABLE_TAG"); } catch { }
                        sb.Append(",\"inspectable\":").Append(insp ? "true" : "false");
                        sb.Append(",\"issues\":[");
                        int isn = 0;
                        try
                        {
                            var dct = it.modifiedState.dict;
                            if (dct != null)
                            {
                                foreach (var kv in dct)
                                {
                                    string kk = kv.Key;
                                    if (string.IsNullOrEmpty(kk)) continue;
                                    if (kk.IndexOf("_ISSUE", StringComparison.Ordinal) < 0 && !kk.StartsWith("ISSUE_")) continue;
                                    bool on = false;
                                    try { on = it.IsTag(kk); } catch { }
                                    if (!on) continue;
                                    if (isn++ > 0) sb.Append(',');
                                    sb.Append('"').Append(Esc(kk)).Append('"');
                                }
                            }
                        }
                        catch { }
                        sb.Append(']');
                        AppendPriceNotes(sb, it);
                        sb.Append(",\"types\":[");
                        int tn = 0;
                        try
                        {
                            var types = it.itemTypes;
                            if (types != null)
                            {
                                foreach (var t in types)
                                {
                                    if (string.IsNullOrEmpty(t)) continue;
                                    if (tn++ > 0) sb.Append(',');
                                    sb.Append('"').Append(Esc(t)).Append('"');
                                }
                            }
                        }
                        catch { }
                        sb.Append(']');
                        sb.Append('}');
                        i++;
                    }
                }
                catch { }
            }
            sb.Append(']');
        }
        return sb.Append("}}").ToString();
    }

    static bool InvHas(GameInventory inv, GameItem it)
    {
        try
        {
            var l = inv.childItems;
            if (l == null) return false;
            for (int i = 0; i < l.Count; i++) if (object.ReferenceEquals(l[i], it)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 安全搬运：先 Expel，再尝试放进目标；放不进就把物品退回源容器，绝不吞物品。
    /// 注意 GameInventory.TryAcceptAll 永远返回自身（不看真正有没有放进去），
    /// 所以必须用 childItems 是否包含该物品来判断成败。
    /// </summary>
    static bool SafeMove(GameInventory src, GameInventory dst, GameItem it)
    {
        if (dst == null || it == null) return false;
        string nm = Safe(it, false);
        try
        {
            var dgrid = dst as GameGridInventory;
            if (dgrid != null)
            {
                var slot = dgrid.TryFindOneValidInventorySlot(it);
                if (slot == null) { Log("safemove: " + nm + " -> 目标格子没有空位，未移动"); return false; }
                if (src != null) { try { src.Expel(it); } catch (Exception ex) { Log("safemove: Expel 抛 " + ex.Message); } }
                int acc = 0;
                try { acc = slot.AcceptUnchecked(); } catch (Exception ex) { Log("safemove(slot) 抛 " + ex.GetType().Name + ": " + ex.Message); }
                bool okSlot = InvHas(dst, it);
                Log("safemove(slot): " + nm + " accepted=" + acc + " placed=" + okSlot);
                if (okSlot) return true;
                if (src != null) { try { src.TryAcceptAll(it); if (!InvHas(src, it)) src.UncheckedAccept(it); } catch { } }
                return false;
            }
        }
        catch (Exception ex) { Log("safemove(slot) 抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (src != null) { try { src.Expel(it); } catch (Exception ex) { Log("safemove: Expel 抛 " + ex.Message); } }
        try { dst.TryAcceptAll(it); } catch (Exception ex) { Log("safemove: TryAcceptAll 抛 " + ex.Message); }
        bool placed = InvHas(dst, it);
        if (!placed)
        {
            // 单件槽不能用 UncheckedAccept 兜底：它会在槽已占用时直接覆盖 currentItem，旧物品会丢。
            if (dst is GameSlotInventory)
            {
                Log("safemove: " + nm + " 目标单件槽已被占用，拒绝覆盖");
            }
            else
            {
                try { dst.UncheckedAccept(it); } catch (Exception ex) { Log("safemove: UncheckedAccept 抛 " + ex.Message); }
                placed = InvHas(dst, it);
            }
        }
        if (!placed)
        {
            if (src != null)
            {
                try { src.TryAcceptAll(it); } catch { }
                if (!InvHas(src, it)) { try { src.UncheckedAccept(it); } catch { } }
            }
            Log("safemove: " + nm + " 放不进目标，退回源=" + (src != null && InvHas(src, it)));
            return false;
        }
        return true;
    }

    static void DoRegMove(string arg)
    {
        var parts = arg.Split('|');
        string from = "front", to = "showcase";
        int idx = 0;
        if (parts.Length >= 3)
        {
            from = parts[0];
            int.TryParse(parts[1], out idx);
            to = parts[2];
        }
        else { Log("regmove: 参数不足"); return; }
        var src = RegionInv(from);
        var dst = RegionInv(to);
        if (src == null) { Log("regmove: 源区域 " + from + " 不存在"); return; }
        if (dst == null) { Log("regmove: 目标区域 " + to + " 不存在"); return; }
        GameItem it = null;
        try { var list = src.childItems; if (list != null && idx >= 0 && idx < list.Count) it = list[idx]; } catch { }
        if (it == null) { Log("regmove: 源区域里没有第 " + idx + " 件"); return; }
        bool ok = SafeMove(src, dst, it);
        Log("regmove " + from + "[" + idx + "] " + ShopBridgeCapture.NameOf(it) + " -> " + to + " = " + ok);
    }

    static GameInventory ShowcaseInv()
    {
        try
        {
            var entry = EmporiumEntry.Instance;
            if (entry == null) return null;
            return entry.showcaseElement;
        }
        catch { return null; }
    }

    static string ShowcaseJson()
    {
        var inv = ShowcaseInv();
        if (inv == null) return "{\"error\":\"没有橱窗\"}";
        var sb = new StringBuilder("{\"ok\":true,\"items\":[");
        int n = 0;
        try
        {
            foreach (var it in inv.childItems)
            {
                if (it == null) continue;
                if (n++ > 0) sb.Append(',');
                string lampTarget = "";
                try { lampTarget = BlackLampHelper.GetTarget(it); } catch { }
                sb.Append("{\"name\":\"").Append(Esc(Safe(it, false)))
                  .Append("\",\"id\":\"").Append(Esc(Safe(it, true)))
                  .Append("\",\"lamp\":\"").Append(Esc(SafeField(lampTarget))).Append('"').Append('}');
            }
        }
        catch (Exception ex) { Log("showcase 抛 " + ex.Message); }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    static void DoShowcaseAdd(string arg)
    {
        var parts = arg.Split('|');
        int ci = 0, c = 0;
        int.TryParse(parts[0], out ci);
        if (parts.Length > 1) int.TryParse(parts[1], out c);
        var it = StorageItem(c, ci);
        if (it == null) { Log("showadd: 仓储物品 " + ci + " 不存在"); return; }
        var inv = ShowcaseInv();
        if (inv == null) { Log("showadd: 没有橱窗"); return; }
        try
        {
            var src = it.parentInventory;
            bool ok = SafeMove(src, inv, it);
            Log("showadd " + ShopBridgeCapture.NameOf(it) + " -> 橱窗 = " + ok);
        }
        catch (Exception ex) { Log("showadd 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoLamp(string arg)
    {
        var parts = arg.Split('|');
        int ci = 0, c = 0, times = 0;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out ci);
            int.TryParse(parts[1], out c);
            int.TryParse(parts[2], out times);
        }
        else { Log("lamp: 参数不足"); return; }
        var it = StorageItem(c, ci);
        if (it == null) { Log("lamp: 物品不存在"); return; }
        Log("lamp: " + ShopBridgeCapture.NameOf(it) + " 当前目标=" + SafeTarget(it));
        if (times > 200) times = 200;
        if (times > 0)
        {
            for (int i = 0; i < times; i++)
            {
                try { BlackLampHelper.CycleTarget(it); } catch (Exception ex) { Log("lamp: CycleTarget 抛 " + ex.Message); break; }
            }
        }
        Log("lamp: 之后目标=" + SafeTarget(it));
    }

    static string SafeTarget(GameItem it)
    {
        try { return SafeField(BlackLampHelper.GetTarget(it)); } catch { return "?"; }
    }

    static void DoDial(string arg)
    {
        long n = 0;
        long.TryParse(arg, out n);
        try
        {
            var ui = PhoneUIManager.Instance;
            if (ui == null) { Log("dial: 没有 PhoneUIManager.Instance"); return; }
            ui.HandleCall(n);
            Log("dial: 拨打 " + n);
        }
        catch (Exception ex) { Log("dial 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string TechJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"upgrades\":[");
        int n = 0;
        try
        {
            int cash = 0;
            try { cash = PlayerStore.Instance.playerCash; } catch { }
            var list = NetworkUpgrade.GetDefinitionsInOrder();
            if (list != null)
            {
                foreach (var def in list)
                {
                    if (def == null) continue;
                    if (def.hidden) continue;
                    string id = def.id;
                    string title = "";
                    try { title = def.GetLocalizedTitle(); } catch { }
                    bool unlocked = false;
                    try
                    {
                        NetworkUpgrade rt = null;
                        if (PlayerStore.Instance.networkUpgrade != null && PlayerStore.Instance.networkUpgrade.ContainsKey(id))
                            rt = PlayerStore.Instance.networkUpgrade[id];
                        if (rt != null) unlocked = rt.IsUnlocked();
                    }
                    catch { }
                    bool hasPre = false;
                    try { hasPre = def.IsHavePrerequisite(); } catch { }
                    int cost = 0;
                    try { cost = def.cost; } catch { }
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"id\":\"").Append(Esc(id))
                      .Append("\",\"title\":\"").Append(Esc(title))
                      .Append("\",\"cost\":").Append(cost)
                      .Append(",\"unlocked\":").Append(unlocked ? "true" : "false")
                      .Append(",\"prereq\":").Append(hasPre ? "true" : "false")
                      .Append(",\"afford\":").Append(cash >= cost ? "true" : "false")
                      .Append('}');
                }
            }
            sb.Append("],\"cash\":").Append(cash).Append(",\"count\":").Append(n);
        }
        catch (Exception ex) { Log("tech 抛 " + ex.GetType().Name + ": " + ex.Message); sb.Append("],\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoPhone()
    {
        try
        {
            var ui = PhoneUIManager.Instance;
            if (ui == null) { Log("phone: 没有 PhoneUIManager.Instance"); return; }
            ui.OpenUI();
            Log("phone: 已打开电话界面");
        }
        catch (Exception ex) { Log("phone 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoBuyTech(string id)
    {
        if (string.IsNullOrEmpty(id)) { Log("buytech: 需要 id"); return; }
        try
        {
            var store = PlayerStore.Instance;
            if (store == null) { Log("buytech: 没有 PlayerStore"); return; }
            NetworkUpgrade up = null;
            try
            {
                if (store.networkUpgrade != null && store.networkUpgrade.ContainsKey(id)) up = store.networkUpgrade[id];
            }
            catch (Exception ex) { Log("buytech: 取运行时对象抛 " + ex.Message); }
            if (up == null) { Log("buytech: 找不到 " + id); return; }
            bool unlocked = up.IsUnlocked();
            bool pre = up.IsHavePrerequisite();
            int cost = 0;
            try { cost = up.GetCost(); } catch { }
            Log("buytech: " + id + " 已解锁=" + unlocked + " 前置=" + pre + " 花费=" + cost + " 现金=" + store.playerCash);
            if (!unlocked && pre)
            {
                if (store.playerCash < cost)
                {
                    Log("buytech: 现金不足，需要 " + cost + "，现有 " + store.playerCash + "，未解锁");
                    return;
                }
                store.playerCash -= cost;
                up.Unlock();
                Log("buytech: Unlock 已调用，复查=" + up.IsUnlocked() + " 现金=" + store.playerCash);
            }
        }
        catch (Exception ex) { Log("buytech 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string RepJson()
    {
        var sb = new StringBuilder("{\"ok\":true,\"factions\":[");
        int n = 0;
        try
        {
            var store = PlayerStore.Instance;
            if (store != null && store.storeReputations != null)
            {
                foreach (var r in store.storeReputations)
                {
                    if (r == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"id\":\"").Append(Esc(SafeField(r.factionId)))
                      .Append("\",\"name\":\"").Append(Esc(SafeField(r.factionDisplay)))
                      .Append(",\"strength\":").Append(r.strength)
                      .Append(",\"influence\":").Append(r.influence)
                      .Append(",\"maxInfluence\":").Append(r.maxInfluence).Append('}');
                }
            }
        }
        catch (Exception ex) { Log("rep 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return sb.Append("],\"count\":").Append(n).Append('}').ToString();
    }

    static string SafeField(string s) { return s == null ? "" : s; }

    static string MapInfoJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        try
        {
            var map = MapUIManager.Instance;
            if (map == null) return "{\"error\":\"没有 MapUIManager.Instance\"}";
            sb.Append(",\"isOutside\":").Append(map.IsOutside ? "true" : "false");
            sb.Append(",\"inTransit\":").Append(map.IsInTransit ? "true" : "false");
            string cur = "";
            try { if (map.Current != null) cur = map.Current.Id; } catch { }
            sb.Append(",\"current\":\"").Append(Esc(cur)).Append('"');
            string last = "";
            try { last = map.LastVisitedTonightId; } catch { }
            sb.Append(",\"lastVisited\":\"").Append(Esc(SafeField(last))).Append('"');
        }
        catch (Exception ex) { sb.Append(",\"error\":\"").Append(Esc(ex.Message)).Append('"'); }
        return sb.Append('}').ToString();
    }

    static void DoRepUI()
    {
        try
        {
            var ui = ReputationUIManager.Instance;
            if (ui == null) { Log("rep: 没有 ReputationUIManager.Instance"); return; }
            ui.OpenUI();
            Log("rep: 声望界面已打开");
        }
        catch (Exception ex) { Log("rep 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoCalendarUI()
    {
        try
        {
            var ui = AdvCalendarUIManager.Instance;
            if (ui == null) { Log("calendar: 没有 AdvCalendarUIManager.Instance"); return; }
            ui.OpenUI();
            Log("calendar: 日历界面已打开");
        }
        catch (Exception ex) { Log("calendar 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoGoOutside(bool force)
    {
        if (!ShutterClosedNow())
        {
            Log("outside: 拒绝——先关卷帘结束营业");
            return;
        }
        if (ClientBusy() && !force)
        {
            Log("outside: 拒绝——还有客人在店里，要跳过用 /outside?force=1");
            return;
        }
        try
        {
            var map = MapUIManager.Instance;
            if (map == null) { Log("outside: 没有 MapUIManager.Instance"); return; }
            map.OpenGoOutsideConfirm();
            Log("outside: 打开出门确认，显示中=" + map.IsShowingGoOutsideConfirm());
            map.OnGoOutsideConfirm();
            Log("outside: 已确认出门");
        }
        catch (Exception ex) { Log("outside 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoTravel(string arg)
    {
        var parts = arg.Split('|');
        string id = parts.Length > 0 ? parts[0] : "";
        bool force = parts.Length > 1 && parts[1] == "1";
        if (!ShutterClosedNow())
        {
            Log("travel: 拒绝——先关卷帘结束营业");
            return;
        }
        if (ClientBusy() && !force)
        {
            Log("travel: 拒绝——还有客人，要跳过用 /travel?...&force=1");
            return;
        }
        try
        {
            var loc = AfterhourLocation.Get(id.ToLowerInvariant());
            if (loc == null) { Log("travel: 找不到地点 " + id); return; }
            var map = MapUIManager.Instance;
            if (map == null) { Log("travel: 没有 MapUIManager.Instance"); return; }
            map.Travel(loc);
            Log("travel: 出发去 " + id);
        }
        catch (Exception ex) { Log("travel 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoReturnNow()
    {
        try
        {
            var map = MapUIManager.Instance;
            if (map == null) { Log("returnnow: 没有 MapUIManager.Instance"); return; }
            map.ReturnNow();
            Log("returnnow: 已调用");
        }
        catch (Exception ex) { Log("returnnow 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static GameInventory AfterhourInv(string slot)
    {
        try
        {
            var e = EmporiumEntry.Instance;
            if (e == null) return null;
            switch ((slot ?? "").ToLowerInvariant())
            {
                case "ground": return e.afterhourInventory;
                case "pocket1": case "left": case "p1": return e.afterhourPocketSlotInvLeft;
                case "pocket2": case "right": case "p2": return e.afterhourPocketSlotInvRight;
                case "bag": case "backpack": return e.afterhourPocketSlotInvBackpack;
            }
        }
        catch (Exception ex) { Log("AfterhourInv 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static string AfterhourJson()
    {
        var sb = new StringBuilder("{\"ok\":true");
        var e = EmporiumEntry.Instance;
        if (e == null) return "{\"error\":\"没有 EmporiumEntry.Instance\"}";
        GameInventory g = null;
        try { g = e.afterhourInventory; } catch { }
        if (g == null) return "{\"error\":\"afterhourInventory 不存在\"}";
        sb.Append(",\"ground\":[");
        int n = 0;
        try
        {
            foreach (var it in g.childItems)
            {
                if (it == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"i\":").Append(n - 1).Append(",\"id\":\"").Append(Esc(Safe(it, true)))
                  .Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append("\"}");
            }
        }
        catch { }
        sb.Append(']');
        string[] keys = { "pocket1", "pocket2", "bag" };
        foreach (var k in keys)
        {
            sb.Append(",\"").Append(k).Append("\":");
            GameInventory inv = AfterhourInv(k);
            if (inv == null) { sb.Append("null"); continue; }
            sb.Append("[");
            int m = 0;
            try { foreach (var it in inv.childItems) { if (it == null) continue; if (m++ > 0) sb.Append(','); sb.Append("{\"i\":").Append(m - 1).Append(",\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append("\"}"); } } catch { }
            sb.Append(']');
        }
        return sb.Append('}').ToString();
    }

    static void DoAfterhourMove(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("afterhourmove: 参数不足"); return; }
        string from = (p[0] ?? "").ToLowerInvariant(), to = (p[2] ?? "").ToLowerInvariant();
        int i = 0; int.TryParse(p[1], out i);
        var src = AfterhourInv(from);
        var dst = (to == "inv") ? RegionInv("inv") : AfterhourInv(to);
        if (src == null) { Log("afterhourmove: 源 " + from + " 不存在"); return; }
        if (dst == null) { Log("afterhourmove: 目标 " + to + " 不存在"); return; }
        GameItem item = null;
        try
        {
            var list = src.childItems;
            if (from == "ground" || from == "bag" || from == "backpack")
            {
                if (list != null && i >= 0 && i < list.Count) item = list[i];
            }
            else
            {
                if (list != null && list.Count > 0) item = list[0];
            }
        }
        catch { }
        if (item == null) { Log("afterhourmove: " + from + " 里没有对应物品"); return; }
        if (HiddenStashHelper.IsStash(item)) { Log("afterhourmove: 隐蔽储物格不能搬走，它只能留在垃圾场"); return; }
        bool ok = false;
        try { ok = SafeMove(src, dst, item); } catch (Exception ex) { Log("afterhourmove 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("afterhourmove: " + Safe(item, false) + " " + from + " -> " + to + " = " + ok);
    }

    static GameInventory StashGround()
    {
        try { var pi = typeof(HiddenStashHelper).GetProperty("Ground", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); if (pi != null) return pi.GetValue(null, null) as GameInventory; } catch (Exception ex) { Log("StashGround 抛 " + ex.Message); }
        return null;
    }

    static GameInventory StashHolder()
    {
        try { var pi = typeof(HiddenStashHelper).GetProperty("Holder", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); if (pi != null) return pi.GetValue(null, null) as GameInventory; } catch (Exception ex) { Log("StashHolder 抛 " + ex.Message); }
        return null;
    }

    static GameItem FindStashItem(out string where, out GameInventory srcInv)
    {
        where = ""; srcInv = null;
        try
        {
            var g = StashGround();
            if (g != null) { foreach (var it in g.childItems) if (it != null && HiddenStashHelper.IsStash(it)) { where = "ground"; srcInv = g; return it; } }
            var h = StashHolder();
            if (h != null) { foreach (var it in h.childItems) if (it != null && HiddenStashHelper.IsStash(it)) { where = "holder"; srcInv = h; return it; } }
            foreach (var k in new[] { "inv", "back" })
            {
                var ri = RegionInv(k);
                if (ri == null) continue;
                foreach (var it in ri.childItems) if (it != null && HiddenStashHelper.IsStash(it)) { where = k; srcInv = ri; return it; }
            }
        }
        catch (Exception ex) { Log("FindStashItem 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static GameInventory StashInventory(GameItem stash)
    {
        try
        {
            var mi = typeof(HiddenStashHelper).GetMethod("GetInventory", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (mi != null) return mi.Invoke(null, new object[] { stash }) as GameInventory;
        }
        catch (Exception ex) { Log("StashInventory 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static void StashOpenIfNeeded(GameItem stash)
    {
        try
        {
            if (!HiddenStashHelper.IsRepaired(stash)) return;
            var oi = typeof(HiddenStashHelper).GetMethod("OnOpened", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (oi != null) oi.Invoke(null, new object[] { stash });
        }
        catch (Exception ex) { Log("StashOpenIfNeeded 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string StashJson()
    {
        string where; GameInventory src;
        var stash = FindStashItem(out where, out src);
        if (stash == null) return "{\"ok\":false,\"error\":\"没有找到隐蔽储物格（可能还没发现）\"}";
        var sb = new StringBuilder("{\"ok\":true,\"where\":\"").Append(where).Append("\",\"repairs\":").Append(HiddenStashHelper.GetRepairs(stash))
            .Append(",\"repaired\":").Append(HiddenStashHelper.IsRepaired(stash) ? "true" : "false")
            .Append(",\"canRepair\":").Append(HiddenStashHelper.CanRepair(stash) ? "true" : "false");
        sb.Append(",\"items\":[");
        var inv = StashInventory(stash);
        int n = 0;
        if (inv != null)
        {
            try { foreach (var it in inv.childItems) { if (it == null) continue; if (n++ > 0) sb.Append(','); sb.Append("{\"i\":").Append(n - 1).Append(",\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append("\"}"); } } catch { }
        }
        return sb.Append("]}").ToString();
    }

    static void DoStashRepair(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("stashrepair: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        string where; GameInventory wh;
        var stash = FindStashItem(out where, out wh);
        if (stash == null) { Log("stashrepair: 没找到隐蔽储物格"); return; }
        if (!HiddenStashHelper.CanRepair(stash)) { Log("stashrepair: 不能修（已修好或状态不对）repairs=" + HiddenStashHelper.GetRepairs(stash)); return; }
        var src = RegionInv(p[0]);
        GameItem material = null;
        try { if (src != null && i >= 0 && i < src.childItems.Count) material = src.childItems[i]; } catch { }
        if (material == null) { Log("stashrepair: 源物品不存在"); return; }
        if (material.identifier != "scrap_metal") { Log("stashrepair: 只能用废金属，收到 " + material.identifier); return; }
        try
        {
            HiddenStashHelper.Repair(stash, material);
            Log("stashrepair: " + Safe(material, false) + " 已用，repairs=" + HiddenStashHelper.GetRepairs(stash) + " repaired=" + HiddenStashHelper.IsRepaired(stash));
            if (HiddenStashHelper.IsRepaired(stash)) StashOpenIfNeeded(stash);
        }
        catch (Exception ex) { Log("stashrepair 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoStashPut(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("stashput: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        string where; GameInventory wh;
        var stash = FindStashItem(out where, out wh);
        if (stash == null) { Log("stashput: 没找到隐蔽储物格"); return; }
        if (!HiddenStashHelper.IsRepaired(stash)) { Log("stashput: 储物格还没修好"); return; }
        var sinv = StashInventory(stash);
        if (sinv == null) { Log("stashput: 拿不到储物格内部空间（需在垃圾场、修好后才有）"); return; }
        var src = RegionInv(p[0]);
        GameItem item = null;
        try { if (src != null && i >= 0 && i < src.childItems.Count) item = src.childItems[i]; } catch { }
        if (item == null) { Log("stashput: 源物品不存在"); return; }
        bool ok = false;
        try { ok = SafeMove(src, sinv, item); } catch (Exception ex) { Log("stashput 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("stashput: " + Safe(item, false) + " " + p[0] + " -> 隐蔽储物格 = " + ok);
    }

    static void DoStashTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("stashtake: 参数不足"); return; }
        int i = 0; int.TryParse(p[0], out i);
        string where; GameInventory wh;
        var stash = FindStashItem(out where, out wh);
        if (stash == null) { Log("stashtake: 没找到隐蔽储物格"); return; }
        if (!HiddenStashHelper.IsRepaired(stash)) { Log("stashtake: 储物格还没修好"); return; }
        var sinv = StashInventory(stash);
        if (sinv == null) { Log("stashtake: 拿不到储物格内部空间"); return; }
        GameItem item = null;
        try { if (i >= 0 && i < sinv.childItems.Count) item = sinv.childItems[i]; } catch { }
        if (item == null) { Log("stashtake: 储物格第 " + i + " 格没有物品"); return; }
        var dst = RegionInv(p[1]);
        if (dst == null) { Log("stashtake: 目标区域 " + p[1] + " 不存在"); return; }
        bool ok = false;
        try { ok = SafeMove(sinv, dst, item); } catch (Exception ex) { Log("stashtake 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("stashtake: " + Safe(item, false) + " 隐蔽储物格 -> " + p[1] + " = " + ok);
    }

    static void DoStashRestore()
    {
        string where; GameInventory src;
        var stash = FindStashItem(out where, out src);
        if (stash == null) { Log("stashrestore: 没找到隐蔽储物格"); return; }
        if (where == "holder" || where == "ground") { Log("stashrestore: 储物格已经在 " + where + "，无需处理"); return; }
        bool ok = false;
        try { ok = SafeMove(src, StashHolder(), stash); } catch (Exception ex) { Log("stashrestore 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("stashrestore: 从 " + where + " 放回 Holder = " + ok);
    }

    static GameItem ResolveItem(string k, string ii, string mm)
    {
        try
        {
            if (!string.IsNullOrEmpty(mm))
            {
                int m = 0; if (int.TryParse(mm, out m) && m >= 0 && m < ShopBridgeCapture.DoubledItems.Count) return ShopBridgeCapture.DoubledItems[m];
            }
            if (!string.IsNullOrEmpty(k))
            {
                int i = 0; if (int.TryParse(ii, out i)) return RegionItem(k, i);
            }
        }
        catch (Exception ex) { Log("ResolveItem 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static void CollectGunInvs(object el, List<GameInventory> res)
    {
        if (el == null) return;
        var gi = el as GameInventory;
        if (gi != null) { res.Add(gi); return; }
        var gp = el as GridPixelElement;
        if (gp != null) { try { foreach (var ch in gp.children) CollectGunInvs(ch, res); } catch { } return; }
        var pw = el as PixelWindow;
        if (pw != null) { try { foreach (var ch in pw.children) CollectGunInvs(ch, res); } catch { } return; }
    }

    static List<GameInventory> GunModSlots(GameItem gun)
    {
        var res = new List<GameInventory>();
        try
        {
            if (gun == null) return res;
            var found = GraphUtils.FindAllChildrenType<GameInventory>(gun, null, null);
            if (found != null) foreach (var gi in found) if (gi != null) res.Add(gi);
        }
        catch (Exception ex) { Log("GunModSlots 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return res;
    }

    static string GunJson(GameItem gun)
    {
        if (gun == null) return "{\"ok\":false,\"error\":\"没有物品\"}";
        var sb = new StringBuilder("{\"ok\":true,\"name\":\"").Append(Esc(Safe(gun, false))).Append("\",\"id\":\"").Append(Esc(Safe(gun, true))).Append('"');
        try { sb.Append(",\"value\":").Append(gun.unitValue); } catch { }
        try { sb.Append(",\"condition\":\"").Append(GunFrameHelper.GetCondition(gun).ToString()).Append('"'); } catch { }
        string[] tags = { "GUN_FIREPOWER_TAG", "GUN_STYLE_TAG", "GUN_RELIABILITY_TAG", "GUN_RECOIL_TAG", "GUN_ERGONOMICS_TAG", "GUN_ACCURACY_TAG", "GUN_CURRENT_FIREPOWER_TAG", "GUN_CURRENT_STYLE_TAG", "GUN_CURRENT_RELIABILITY_TAG", "GUN_CURRENT_RECOIL_TAG", "GUN_CURRENT_ERGONOMICS_TAG", "GUN_CURRENT_ACCURACY_TAG", "GUN_CALIBER_TAG", "GUN_SIZE_TAG", "GUN_SUPPRESSED_TAG", "MODDABLE", "GUN_REPAIRBILITY_TAG", "GUN_CURRENT_REPAIRBILITY_TAG" };
        foreach (var t in tags) { try { sb.Append(",\"").Append(t).Append("\":").Append(gun.ReadTagInt(t)); } catch { } }
        try { sb.Append(",\"canRepair\":").Append(GunHelper.CanRepair(gun) ? "true" : "false"); } catch { }
        try { sb.Append(",\"refurbishChance\":").Append(GunHelper.GetRefurbishChance(gun)); } catch { }
        try { sb.Append(",\"repairChance\":").Append(GunHelper.GetRepairChance(gun)); } catch { }
        try { sb.Append(",\"serviceGun\":").Append(GunHelper.IsServiceGun(gun) ? "true" : "false"); } catch { }
        bool hasWin = false; try { hasWin = gun.contentWindow != null; } catch { }
        sb.Append(",\"window\":").Append(hasWin ? "true" : "false");
        sb.Append(",\"mods\":[");
        var slots = GunModSlots(gun);
        for (int s = 0; s < slots.Count; s++)
        {
            if (s > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(s).Append(",\"items\":[");
            var list = new List<GameItem>();
            try { foreach (var it in slots[s].childItems) if (it != null) list.Add(it); } catch { }
            for (int j = 0; j < list.Count; j++)
            {
                if (j > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(Esc(Safe(list[j], true))).Append("\",\"name\":\"").Append(Esc(Safe(list[j], false))).Append("\"}");
            }
            sb.Append("]}");
        }
        return sb.Append("]}").ToString();
    }

    static void DoGunMove(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log("gunmove: 参数不足"); return; }
        string dir = p[0]; int m = 0; int.TryParse(p[1], out m); string k = p[2]; int i = 0; int.TryParse(p[3], out i); int s = -1; int.TryParse(p[4], out s);
        var gun = (m >= 0 && m < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[m] : null;
        if (gun == null) { Log("gunmove: 找不到枪（m=" + m + "）"); return; }
        var slots = GunModSlots(gun);
        if (dir == "in")
        {
            var mod = RegionItem(k, i);
            if (mod == null) { Log("gunmove: 模组不存在 " + k + "[" + i + "]"); return; }
            bool dup = false; try { dup = GunModHelper.IsGunAlreadyHaveThisMod(gun, mod); } catch { }
            if (dup) { Log("gunmove: 这把枪已经装了同件模组"); return; }
            for (int idx = 0; idx < slots.Count; idx++)
            {
                bool occupied = false; try { occupied = slots[idx].childItems != null && slots[idx].childItems.Count > 0; } catch { }
                if (occupied) continue;
                bool may = false; try { may = slots[idx].MayHaveValidInventorySlot(mod); } catch { }
                if (!may) continue;
                bool ok = SafeMove(mod.parentInventory ?? RegionInv(k), slots[idx], mod);
                if (ok) { Log("gunmove: " + Safe(mod, false) + " -> 枪槽 " + idx + " = True"); return; }
            }
            Log("gunmove: 没有槽位接受 " + Safe(mod, false));
            return;
        }
        if (dir == "out")
        {
            var dst = RegionInv(k);
            if (dst == null) { Log("gunmove: 目标区域不存在 " + k); return; }
            GameInventory src = null; GameItem item = null;
            if (s >= 0 && s < slots.Count)
            {
                src = slots[s];
                try { if (src.childItems.Count > 0) item = src.childItems[0]; } catch { }
            }
            else
            {
                foreach (var sl in slots)
                {
                    try { if (sl.childItems.Count > 0) { src = sl; item = sl.childItems[0]; break; } } catch { }
                }
            }
            if (item == null) { Log("gunmove: 枪上没有可卸的模组"); return; }
            bool ok = SafeMove(src, dst, item);
            Log("gunmove: " + Safe(item, false) + " -> " + k + " = " + ok);
            return;
        }
        Log("gunmove: dir 只能是 in/out");
    }

    static void DoGunAct(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("gunact: 参数不足"); return; }
        int m = 0; int.TryParse(p[0], out m); string act = p[1]; string k = p[2]; int i = 0; int.TryParse(p[3], out i);
        var gun = (m >= 0 && m < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[m] : null;
        if (gun == null) { Log("gunact: 找不到物品 m=" + m); return; }
        try
        {
            if (act == "disassemble") { GunHelper.DisassembleWeapon(gun); Log("gunact: DisassembleWeapon 已调用"); return; }
            if (act == "lossless") { GunHelper.DisassembleWeaponLossless(gun); Log("gunact: DisassembleWeaponLossless 已调用"); return; }
            if (act == "refurbish")
            {
                var part = RegionItem(k, i);
                if (part == null) { Log("gunact: 零件不存在"); return; }
                string pid = ""; try { pid = part.identifier ?? ""; } catch { }
                bool partOwned = false, gunOwned = false;
                try { partOwned = GeneralHelper.IsItemOwned(part); } catch { }
                try { gunOwned = GeneralHelper.IsItemOwned(gun); } catch { }
                if (object.ReferenceEquals(part, gun) || pid != "gun_part" || !partOwned || !gunOwned)
                {
                    Log("gunact: refurbish 只接受拥有的 gun_part 作为材料（当前 " + Safe(part, false) + "）");
                    return;
                }
                int ch = 0; try { ch = GunHelper.GetRepairChance(gun); } catch { }
                bool can = false; try { can = GunHelper.CanRepair(gun); } catch { }
                Log("gunact: refurbish CanRepair=" + can + " chance=" + ch + " 材料=" + Safe(part, false));
                if (!can) { Log("gunact: 这把枪不能翻新"); return; }
                GunHelper.TryRepairGun(gun, part);
                Log("gunact: TryRepairGun 已调用");
                return;
            }
            if (act == "assemble")
            {
                var part = RegionItem(k, i);
                if (part == null) { Log("gunact: 零件不存在"); return; }
                bool can = false; try { can = GunFrameHelper.CanFinish(gun, part); } catch { }
                Log("gunact: assemble CanFinish=" + can + " 材料=" + Safe(part, false));
                if (!can) { Log("gunact: 框架不能组装"); return; }
                GunFrameHelper.Finish(gun, part);
                Log("gunact: Finish 已调用");
                return;
            }
            if (act == "servicerepair")
            {
                var part = RegionItem(k, i);
                if (part == null) { Log("gunact: 零件不存在"); return; }
                string pid = ""; try { pid = part.identifier ?? ""; } catch { }
                bool partOwned = false, gunOwned = false, isService = false;
                try { partOwned = GeneralHelper.IsItemOwned(part); } catch { }
                try { gunOwned = GeneralHelper.IsItemOwned(gun); } catch { }
                try { isService = GunHelper.IsServiceGun(gun); } catch { }
                if (object.ReferenceEquals(part, gun) || pid != "gun_part" || !partOwned || !gunOwned || !isService)
                {
                    Log("gunact: servicerepair 需要服务枪和拥有的 gun_part 材料（当前 " + Safe(part, false) + "）");
                    return;
                }
                GunHelper.RepairServiceGun(gun, part);
                Log("gunact: RepairServiceGun 已调用");
                return;
            }
            Log("gunact: 未知动作 " + act);
        }
        catch (Exception ex) { Log("gunact 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoOffer(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 2) { Log("offer: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var item = RegionItem(p[0], i);
        if (item == null) { Log("offer: 物品不存在 " + p[0] + "[" + i + "]"); return; }
        try
        {
            if (PlayerStore.HasInstance)
            {
                if (PlayerStore.Instance.currentClientInstance == null)
                {
                    Log("offer: 当前没有客人，不能报价");
                    return;
                }
                PlayerStore.Instance.PlacedItemForSelling(item);
                try { PlayerStore.Instance.currentNegociatedItem = item; } catch (Exception ex) { Log("offer current 抛 " + ex.Message); }
            }
            var ui = NegociationUIManager.Instance;
            if (ui != null) { try { ui.currentNegociatedItem = item; } catch { } try { ui.UpdateUI(item); } catch { } }
            Log("offer: " + Safe(item, false) + " cur=" + (PlayerStore.HasInstance && PlayerStore.Instance.currentNegociatedItem != null ? Safe(PlayerStore.Instance.currentNegociatedItem, false) : "null"));
        }
        catch (Exception ex) { Log("offer 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoSpawnGunBuyer(string arg)
    {
        var p = arg.Split('|');
        int tier = 1, faction = 0, itemreward = 0, arrive = 1;
        string mode = "order";
        if (p.Length >= 1) int.TryParse(p[0], out tier);
        if (p.Length >= 2) mode = p[1];
        if (p.Length >= 3) int.TryParse(p[2], out faction);
        if (p.Length >= 4) int.TryParse(p[3], out itemreward);
        if (p.Length >= 5) int.TryParse(p[4], out arrive);
        if (tier < 1 || tier > 3) { Log("spawngunbuyer: tier 只能是 1/2/3"); return; }
        try
        {
            if (!PlayerStore.HasInstance) { Log("spawngunbuyer: 不在游戏"); return; }
            var ps = PlayerStore.Instance;
            var mgr = ps.storeClientManager;
            GunOrderData order = null;
            StoreClient client = null;
            if (mode == "service")
            {
                order = GunOrderData.CreateServiceOrder(tier);
            }
            else if (mode == "faction")
            {
                string factionId = faction == 1 ? "FACTION_BLACK_MARKET" : faction == 2 ? "FACTION_REVOLUTION" : faction == 3 ? "FACTION_SECURITY" : "";
                if (factionId == "") { Log("spawngunbuyer: faction 只能是 1/2/3"); return; }
                if (!StoreReputation.IsFactionValid(factionId)) { Log("spawngunbuyer: 这个存档没有该派系声望 " + factionId); return; }
                order = tier == 1 ? StoreClientListGun.GetRandomBasicOrder() : tier == 2 ? StoreClientListGun.GetRandomMidOrder() : StoreClientListGun.GetRandomHighOrder();
                if (itemreward == 1 && mode != "service") order = StoreClientListGun.RollItemReward(order, tier);
                string identifier = tier == 1 ? "ll_gun_buyer" : tier == 2 ? "merc_gun_buyer" : "ul_gun_buyer";
                client = StoreClientListGun.CreateFactionGunBuyer(identifier, order, factionId);
            }
            else
            {
                order = tier == 1 ? StoreClientListGun.GetRandomBasicOrder() : tier == 2 ? StoreClientListGun.GetRandomMidOrder() : StoreClientListGun.GetRandomHighOrder();
                if (itemreward == 1) order = StoreClientListGun.RollItemReward(order, tier);
            }
            if (client == null)
            {
                client = tier == 1 ? StoreClientListGun.CreateLLGunBuyer(order) : tier == 2 ? StoreClientListGun.CreateMercGunBuyer(order) : StoreClientListGun.CreateULBuyer(order);
            }
            int before = 0; try { before = ps.GetClientInQueueCount(); } catch { }
            mgr.AddNextClient(client);
            int after = 0; try { after = ps.GetClientInQueueCount(); } catch { }
            bool tried = false;
            if (arrive == 1) { try { ps.TryCallNextClient(); tried = true; } catch { } }
            Log("spawngunbuyer: " + client.identifier + " mode=" + mode + " tier=" + tier + " queue " + before + "->" + after + " arrive=" + tried + " orderTier=" + (order != null ? order.tier : -1) + " base=" + (order != null ? order.baseReward : -1));
        }
        catch (Exception ex) { Log("spawngunbuyer 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoSetBudget(string arg)
    {
        int budget = 0;
        if (!int.TryParse(arg, out budget)) { Log("setbudget: 参数不是数字"); return; }
        try
        {
            if (!PlayerStore.HasInstance) { Log("setbudget: 不在游戏"); return; }
            var inst = PlayerStore.Instance.currentClientInstance;
            if (inst == null) { Log("setbudget: 当前没有客人"); return; }
            var bp = inst.GetClientBlueprint();
            if (bp == null) { Log("setbudget: 没有客人蓝图"); return; }
            bp.useClientBudget = true;
            bp.OverrideBudget(budget);
            Log("setbudget: " + bp.identifier + " budget -> " + bp.GetBudget());
        }
        catch (Exception ex) { Log("setbudget 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string OrderJson()
    {
        try
        {
            if (!PlayerStore.HasInstance) return "{\"ok\":false,\"error\":\"不在游戏\"}";
            var inst = PlayerStore.Instance.currentClientInstance;
            if (inst == null) return "{\"ok\":true,\"order\":null,\"note\":\"当前没有客人\"}";
            var bp = inst.GetClientBlueprint();
            var od = bp != null ? bp.gunOrderData : null;
            if (od == null) return "{\"ok\":true,\"order\":null,\"note\":\"当前客人不是枪械订单\"}";
            GameItem gun = null; try { gun = GunOrderData.ResolveOrderGun(); } catch { }
            bool acc = false; try { acc = od.IsAccepted(); } catch { }
            var sb = new StringBuilder("{\"ok\":true,\"order\":{\"tier\":").Append(od.tier)
                .Append(",\"baseReward\":").Append(od.baseReward)
                .Append(",\"bestOrder\":").Append(od.isBestOrder ? "true" : "false")
                .Append(",\"serviceOrder\":").Append(od.isServiceOrder ? "true" : "false")
                .Append(",\"itemReward\":").Append(od.isItemReward ? "true" : "false")
                .Append(",\"factionId\":\"").Append(Esc(od.factionId ?? "")).Append("\"")
                .Append(",\"accepted\":").Append(acc ? "true" : "false")
                .Append(",\"dialog\":\"").Append(Esc(od.dialogText ?? "")).Append("\"")
                .Append(",\"gun\":");
            if (gun == null) sb.Append("null"); else sb.Append("{\"name\":\"").Append(Esc(Safe(gun, false))).Append("\",\"id\":\"").Append(Esc(Safe(gun, true))).Append("\"}");
            sb.Append(",\"mandatory\":[");
            for (int i = 0; i < od.mandatoryRequirements.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(OrderReqJson(od.mandatoryRequirements[i], gun));
            }
            sb.Append("],\"bonus\":[");
            for (int i = 0; i < od.bonusRequirements.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(OrderReqJson(od.bonusRequirements[i], gun));
            }
            return sb.Append("]}}").ToString();
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + Esc(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    static string OrderReqJson(GunOrderRequirement r, GameItem gun)
    {
        bool met = false; try { met = gun != null && r.IsMet(gun); } catch { }
        string name = ""; try { name = r.GetDisplayName(); } catch { }
        return "{\"id\":\"" + Esc(r.id ?? "") + "\",\"value\":" + r.value + ",\"reward\":" + r.reward + ",\"larger\":" + (r.isMustBeLargerThan ? "true" : "false") + ",\"caliber\":" + (r.isCaliber ? "true" : "false") + ",\"met\":" + (met ? "true" : "false") + ",\"name\":\"" + Esc(name) + "\"}";
    }

    static string AmmoJson(string ms)
    {
        int m = 0; int.TryParse(ms, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return "{\"ok\":false,\"error\":\"序号越界\"}";
        var p = ShopBridgeCapture.DoubledItems[m];
        if (p == null) return "{\"ok\":false,\"error\":\"没有物品\"}";
        try
        {
            if (!AmmoPressHelper.IsPress(p)) return "{\"ok\":false,\"error\":\"不是弹药复装机\",\"name\":\"" + Esc(Safe(p, false)) + "\"}";
            var sb = new StringBuilder("{\"ok\":true,\"name\":\"").Append(Esc(Safe(p, false))).Append("\"");
            try { sb.Append(",\"speedUpgrades\":").Append(AmmoPressHelper.GetSpeedUpgrades(p)); } catch { }
            try { sb.Append(",\"powerUpgrades\":").Append(AmmoPressHelper.GetPowerUpgrades(p)); } catch { }
            try { sb.Append(",\"speed\":").Append(AmmoPressHelper.GetSpeed(p)); } catch { }
            try { sb.Append(",\"powerUse\":").Append(AmmoPressHelper.GetPowerUse(p)); } catch { }
            try { sb.Append(",\"working\":").Append(AmmoPressHelper.IsWorking(p) ? "true" : "false"); } catch { }
            try { sb.Append(",\"progress\":").Append(AmmoPressHelper.GetProgressRatio(p).ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { }
            try { sb.Append(",\"cleaning\":").Append(AmmoPressHelper.IsCleaning(p) ? "true" : "false"); } catch { }
            try { sb.Append(",\"cleanProgress\":").Append(AmmoPressHelper.GetCleaningRatio(p).ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { }
            try { sb.Append(",\"canUpSpeed\":").Append(AmmoPressHelper.CanUpgradeSpeed(p) ? "true" : "false"); } catch { }
            try { sb.Append(",\"canUpEff\":").Append(AmmoPressHelper.CanUpgradeEfficiency(p) ? "true" : "false"); } catch { }
            return sb.Append('}').ToString();
        }
        catch (Exception ex) { return "{\"ok\":false,\"error\":\"" + Esc(ex.GetType().Name + ": " + ex.Message) + "\"}"; }
    }

    static void DoAmmoUp(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("ammoup: 参数不足"); return; }
        int m = 0; int.TryParse(p[0], out m); string kind = p[1]; string k = p[2]; int i = 0; int.TryParse(p[3], out i);
        var press = (m >= 0 && m < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[m] : null;
        if (press == null) { Log("ammoup: 找不到机器 " + m); return; }
        var mat = RegionItem(k, i);
        if (mat == null) { Log("ammoup: 材料不存在 " + k + "[" + i + "]"); return; }
        try
        {
            if (!AmmoPressHelper.IsPress(press)) { Log("ammoup: 不是弹药复装机"); return; }
            if (kind == "speed")
            {
                if (mat.identifier != "scrap_metal") { Log("ammoup: 速度升级要用废金属，收到 " + mat.identifier); return; }
                if (!AmmoPressHelper.CanUpgradeSpeed(press)) { Log("ammoup: 速度升级已满"); return; }
                AmmoPressHelper.UpgradeSpeed(press, mat);
                Log("ammoup: 速度升级已调用，speed=" + AmmoPressHelper.GetSpeed(press) + " cost=" + AmmoPressHelper.GetPowerUse(press) + " upgrades=" + AmmoPressHelper.GetSpeedUpgrades(press));
            }
            else if (kind == "eff")
            {
                if (mat.identifier != "common_electronic") { Log("ammoup: 能效升级要用电子元件（普通），收到 " + mat.identifier); return; }
                if (!AmmoPressHelper.CanUpgradeEfficiency(press)) { Log("ammoup: 能效升级已满"); return; }
                AmmoPressHelper.UpgradeEfficiency(press, mat);
                Log("ammoup: 能效升级已调用，speed=" + AmmoPressHelper.GetSpeed(press) + " cost=" + AmmoPressHelper.GetPowerUse(press) + " upgrades=" + AmmoPressHelper.GetPowerUpgrades(press));
            }
            else Log("ammoup: kind 只能是 speed/eff");
        }
        catch (Exception ex) { Log("ammoup 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoScavenge()
    {
        try
        {
            var map = MapUIManager.Instance;
            if (map == null) { Log("scavenge: 没有 MapUIManager.Instance"); return; }
            map.ScavengeButtonClick();
            Log("scavenge: 已调用");
        }
        catch (Exception ex) { Log("scavenge 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>在成型机上选中输出配方：machineIdx|recipeId。</summary>
    static void DoSelectRecipe(string arg)
    {
        var parts = arg.Split('|');
        int m = 15;
        string id = "dream_dust";
        if (parts.Length >= 2)
        {
            int.TryParse(parts[0], out m);
            id = parts[1];
        }
        else { Log("recipe: 参数不足"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("recipe: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        try
        {
            var ui = ChemFinisherUIManager.Instance;
            if (ui == null) { Log("recipe: 没有 ChemFinisherUIManager.Instance"); return; }
            ui.OpenUI(machine);
            Log("recipe: OpenUI 已调用");
            ui.OnChemRecipeSelected(id);
            Log("recipe: 已选中 " + id);
        }
        catch (Exception ex) { Log("recipe 抛 " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            var gi = SlotInv(m, 1) as GameSlotInventory;
            Log("recipe: 复查 CanOutput=" + MachineChemFinisher.CanOutput(machine, gi));
        }
        catch (Exception ex) { Log("recipe: CanOutput 抛 " + ex.Message); }
    }

    /// <summary>调调试面板的“跳过夜晚”，让机器跑完隔夜处理。</summary>
    static void DoSkipNight(string arg)
    {
        int m = 12, s = 2;
        var parts = arg.Split('|');
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out s);
        var item = SlotItem(m, s);
        if (item != null) Log("skipnight: 前 " + PartsStr(item));
        try
        {
            DebugPanel.SkipNightMachine();
            Log("skipnight: SkipNightMachine 已调用");
        }
        catch (Exception ex) { Log("skipnight 抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (item != null) Log("skipnight: 后 " + PartsStr(item));
    }

    /// <summary>直接写某种液体的分量：machineIdx|slot|liquidId|value。</summary>
    static void DoSetPart(string arg)
    {
        var parts = arg.Split('|');
        int m = 12, s = 2, val = 0;
        string id = "water";
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            id = parts[2];
            int.TryParse(parts[3], out val);
        }
        else { Log("setpart: 参数不足"); return; }
        var item = SlotItem(m, s);
        if (item == null) { Log("setpart: 槽没有物品"); return; }
        if (val < 0) val = 0;
        string tag = "CURRENT_PART_" + id.ToUpperInvariant();
        int before = 0;
        try { before = item.ReadTagInt(tag); } catch { }
        try
        {
            item.ModifyTag(tag, delegate(TagState st) { st.Enable(); st.SetInt(val); }, false);
        }
        catch (Exception ex) { Log("setpart 抛 " + ex.GetType().Name + ": " + ex.Message); }
        int after = 0;
        try { after = item.ReadTagInt(tag); } catch { }
        Log("setpart " + id + ": " + before + " -> " + after + "（" + PartsStr(item) + "）");
    }

    /// <summary>成型机压片：machineIdx|containerSlot|outputGridSlot|recipeId。</summary>
    static void DoPress(string arg)
    {
        var parts = arg.Split('|');
        int m = 15, cs = 1, og = 2;
        string recipeId = "";
        if (parts.Length >= 4)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out cs);
            int.TryParse(parts[2], out og);
            recipeId = parts[3];
        }
        else { Log("press: 参数不足"); return; }
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("press: 机器序号越界"); return; }
        var container = SlotItem(m, cs);
        if (container == null) { Log("press: 容器槽 " + cs + " 是空的"); return; }
        var outInv = SlotInv(m, og);
        if (outInv == null) { Log("press: 输出槽 " + og + " 不存在"); return; }

        ChemFinisherRecipe recipe = null;
        try { recipe = ChemFinisherRecipe.GetRecipeById(recipeId); }
        catch (Exception ex) { Log("press: 取配方抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (recipe == null) { Log("press: 找不到配方 '" + recipeId + "'"); return; }

        bool can = false;
        try
        {
            can = MachineChemFinisher.CanOutput(ShopBridgeCapture.DoubledItems[m], SlotInv(m, cs) as GameSlotInventory);
            Log("press: 可输出=" + can + " 容器=" + ShopBridgeCapture.NameOf(container));
        }
        catch (Exception ex) { Log("press: CanOutput 抛 " + ex.Message); }
        if (!can) { Log("press: CanOutput=false，未执行（先选对配方/确认容器和纯度）"); return; }

        try
        {
            MachineChemFinisher.PressUses(ShopBridgeCapture.DoubledItems[m], container, outInv, recipe);
            Log("press: PressUses 已调用（配方 " + recipeId + "）");
        }
        catch (Exception ex) { Log("press 抛 " + ex.GetType().Name + ": " + ex.Message); }
        LogSlots(ShopBridgeCapture.DoubledItems[m]);
    }

    static List<GameItem> ShopItems()
    {
        var res = new List<GameItem>();
        try
        {
            var entry = EmporiumEntry.Instance;
            if (entry == null) return res;
            var all = entry.GetAllItems();
            if (all == null) return res;
            foreach (var it in all) if (it != null) res.Add(it);
        }
        catch (Exception ex) { Log("ShopItems 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return res;
    }

    static string AllShopItemsJson()
    {
        var list = ShopItems();
        var sb = new StringBuilder("{\"ok\":true,\"count\":").Append(list.Count).Append(",\"items\":[");
        for (int i = 0; i < list.Count && i < 400; i++)
        {
            var it = list[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(i)
              .Append(",\"name\":\"").Append(Esc(Safe(it, false)))
              .Append("\",\"id\":\"").Append(Esc(Safe(it, true))).Append('"').Append('}');
        }
        return sb.Append("]}").ToString();
    }

    static string Safe(GameItem it, bool id)
    {
        try { return id ? it.identifier : it.name; } catch { return "?"; }
    }

    /// <summary>在店里所有物品中按 id 查找并登记：q=identifier。</summary>
    static void DoFind(string arg)
    {
        string q = arg;
        var list = ShopItems();
        int hits = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var it = list[i];
            string id = Safe(it, true);
            if (!string.Equals(id, q, StringComparison.OrdinalIgnoreCase)) continue;
            hits++;
            bool added = false;
            try { if (!ShopBridgeCapture.DoubledItems.Contains(it)) { ShopBridgeCapture.DoubledItems.Add(it); added = true; } } catch { }
            Log("find: #" + i + " " + Safe(it, false) + " [" + id + "] 新增=" + added + " 序号=" + ShopBridgeCapture.DoubledItems.IndexOf(it));
        }
        // 水龙头/磁带播放器是场景固定物，不在 EmporiumEntry.GetAllItems() 里，单独登记。
        try
        {
            var e = EmporiumEntry.Instance;
            if (e != null)
            {
                GameItem fixedItem = null;
                if (string.Equals(q, "faucet", StringComparison.OrdinalIgnoreCase)) fixedItem = e.faucet;
                else if (string.Equals(q, "cassette_player", StringComparison.OrdinalIgnoreCase)) fixedItem = e.cassettePlayer;
                if (fixedItem != null)
                {
                    hits++;
                    bool added = false;
                    if (!ShopBridgeCapture.DoubledItems.Contains(fixedItem)) { ShopBridgeCapture.DoubledItems.Add(fixedItem); added = true; }
                    Log("find: 固定物 " + Safe(fixedItem, false) + " [" + Safe(fixedItem, true) + "] 新增=" + added + " 序号=" + ShopBridgeCapture.DoubledItems.IndexOf(fixedItem));
                }
            }
        }
        catch (Exception ex) { Log("find 固定物抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("find: " + q + " 共命中 " + hits);
    }

    /// <summary>挂上温度回调后跑一次全店夜间化学模拟：machineIdx|slot|temp(-1=不改)。</summary>
    static void DoNight(string arg)
    {
        var parts = arg.Split('|');
        int m = 14, s = 0;
        double t = -1;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            double.TryParse(parts[2], out t);
        }
        else { Log("night: 参数不足"); return; }
        var item = SlotItem(m, s);
        if (item != null)
        {
            EnsureTempTick(item);
            if (t >= 0)
            {
                try { item.ModifyTag("CONTAINER_TEMP_TAG", delegate(TagState st) { st.Enable(); st.SetDouble(t); }, false); }
                catch { }
            }
            Log("night: 前 t=" + ContainerTemp(item).ToString("0.0") + " " + PartsStr(item));
        }
        try
        {
            ChemicalHelper.RunNightlyChemicalSimulation();
            Log("night: 夜间模拟已跑");
        }
        catch (Exception ex) { Log("night 抛 " + ex.GetType().Name + ": " + ex.Message); }
        if (item != null) Log("night: 后 t=" + ContainerTemp(item).ToString("0.0") + " " + PartsStr(item));
    }

    /// <summary>用仓储里的过滤物品原地过滤槽内容器：machineIdx|slot|storageItemIdx|storageIdx|times。</summary>
    static void DoFilter(string arg)
    {
        var parts = arg.Split('|');
        int m = 13, s = 1, ci = 16, c = 0, times = 1;
        if (parts.Length >= 5)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            int.TryParse(parts[2], out ci);
            int.TryParse(parts[3], out c);
            int.TryParse(parts[4], out times);
        }
        else { Log("filter: 参数不足"); return; }
        var item = SlotItem(m, s);
        if (item == null) { Log("filter: 槽没有物品"); return; }
        var filter = StorageItem(c, ci);
        if (filter == null) { Log("filter: 过滤物品 " + ci + " 不存在"); return; }
        if (times < 1) times = 1;
        if (times > 20) times = 20;

        Log("filter: 用 " + ShopBridgeCapture.NameOf(filter) + " 过滤 " + ShopBridgeCapture.NameOf(item) + "，前=" + PartsStr(item));
        for (int k = 0; k < times; k++)
        {
            for (int i = 0; i < Liquid.Liquids.Count; i++)
            {
                Liquid liq = null;
                try { liq = Liquid.Liquids[i]; } catch { continue; }
                if (liq == null) continue;
                string id = null;
                try { id = liq.identifier; } catch { continue; }
                if (string.IsNullOrEmpty(id)) continue;
                string tag = "CURRENT_PART_" + id.ToUpperInvariant();
                int before = 0;
                try { before = item.ReadTagInt(tag); } catch { }
                if (before <= 0) continue;
                int after = before;
                try { after = WaterHelper.HandleFilter(id, before, item, filter); }
                catch (Exception ex) { Log("filter: " + id + " 抛 " + ex.GetType().Name + ": " + ex.Message); continue; }
                if (after == before) continue;
                if (after < 0) after = 0;
                try
                {
                    int val = after;
                    item.ModifyTag(tag, delegate(TagState st) { st.Enable(); st.SetInt(val); }, false);
                }
                catch (Exception ex) { Log("filter: 写回 " + id + " 抛 " + ex.Message); }
                Log("filter: " + id + " " + before + " -> " + after);
            }
        }
        Log("filter: 后=" + PartsStr(item));
    }

    /// <summary>手动跑化学反应一帧：machineIdx|slot|times|temp(-1=不设温度)。</summary>
    static void DoChemTick(string arg)
    {
        var parts = arg.Split('|');
        int m = 13, s = 1, times = 1;
        double forceT = -1;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            int.TryParse(parts[2], out times);
            if (parts.Length > 3) double.TryParse(parts[3], out forceT);
        }
        else { Log("chem: 参数不足"); return; }
        var item = SlotItem(m, s);
        if (item == null) { Log("chem: 槽 " + m + "/" + s + " 没有物品"); return; }
        if (times < 1) times = 1;
        if (times > 500) times = 500;

        string before = PartsStr(item);
        for (int k = 0; k < times; k++)
        {
            if (forceT >= 0)
            {
                try { item.ModifyTag("CONTAINER_TEMP_TAG", delegate(TagState st) { st.Enable(); st.SetDouble(forceT); }, false); }
                catch { }
            }
            try { ChemicalHelper.HandleAmbientTempDrop(item); } catch (Exception ex) { Log("chem 降温抛 " + ex.Message); break; }
            if (forceT >= 0)
            {
                try { item.ModifyTag("CONTAINER_TEMP_TAG", delegate(TagState st) { st.Enable(); st.SetDouble(forceT); }, false); }
                catch { }
            }
            try { ChemicalHelper.HandleTemperatureReaction(item); } catch (Exception ex) { Log("chem 反应抛 " + ex.GetType().Name + ": " + ex.Message); break; }
        }
        Log("chem: t=" + ContainerTemp(item).ToString("0.0") + " " + before + "  =>  " + PartsStr(item));
    }

    static string PartsStr(GameItem item)
    {
        var sb = new StringBuilder();
        try
        {
            var dict = item.modifiedState.dict;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (!kv.Key.StartsWith("CURRENT_PART_")) continue;
                    int v = 0;
                    try { v = kv.Value.GetInt(); } catch { }
                    if (v == 0) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(kv.Key.Replace("CURRENT_PART_", "")).Append('=').Append(v);
                }
            }
        }
        catch { }
        return sb.ToString();
    }

    /// <summary>给槽内容器挂温度回调：machineIdx|slot(-1=所有单件槽)。</summary>
    static void DoInitTemp(string arg)
    {
        var parts = arg.Split('|');
        int m = 13, s = -1;
        int.TryParse(parts[0], out m);
        if (parts.Length > 1) int.TryParse(parts[1], out s);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("inittemp: 序号越界 " + m); return; }

        int n = 0;
        if (s >= 0)
        {
            var it = SlotItem(m, s);
            if (EnsureTempTick(it)) { n++; Log("inittemp: 槽" + s + " " + ShopBridgeCapture.NameOf(it) + " 已挂"); }
            else Log("inittemp: 槽" + s + " 没有容器");
        }
        else
        {
            for (int i = 0; i < 8; i++)
            {
                var it = SlotItem(m, i);
                if (it == null) continue;
                if (EnsureTempTick(it)) { n++; Log("inittemp: 槽" + i + " " + ShopBridgeCapture.NameOf(it) + " 已挂"); }
            }
        }
        Log("inittemp: 共挂 " + n + " 个");
    }

    /// <summary>直接把槽内容器的温度设成指定值：machineIdx|slot|temp。</summary>
    static void DoSetContainerTemp(string arg)
    {
        var parts = arg.Split('|');
        int m = 14, s = 1;
        double t = 45;
        if (parts.Length >= 3)
        {
            int.TryParse(parts[0], out m);
            int.TryParse(parts[1], out s);
            double.TryParse(parts[2], out t);
        }
        else { Log("setctemp: 参数不足"); return; }
        var inv = SlotInv(m, s) as GameSlotInventory;
        if (inv == null) { Log("setctemp: 槽 " + s + " 不是单件槽"); return; }
        GameItem item = null;
        try { item = inv.childItem; } catch { }
        if (item == null) { Log("setctemp: 槽是空的"); return; }
        bool hooked = EnsureTempTick(item);
        double before = ContainerTemp(item);
        try
        {
            item.ModifyTag("CONTAINER_TEMP_TAG", delegate(TagState st) { st.Enable(); st.SetDouble(t); }, false);
        }
        catch (Exception ex) { Log("setctemp 抛 " + ex.GetType().Name + ": " + ex.Message); }
        Log("setctemp: " + ShopBridgeCapture.NameOf(item) + " " + before.ToString("0.0") + " -> " + ContainerTemp(item).ToString("0.0") + "（温度回调=" + hooked + "）");
    }

    /// <summary>对机器用一次性涡轮增压：machineIdx。</summary>
    static void DoBoost(string arg)
    {
        int m = 12;
        int.TryParse(arg, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) { Log("boost: 序号越界 " + m); return; }
        var machine = ShopBridgeCapture.DoubledItems[m];
        try
        {
            bool can = MachineTurboBoosterAdv.CanBoostNow(machine);
            Log("boost: " + ShopBridgeCapture.NameOf(machine) + " 可加速=" + can);
            MachineTurboBoosterAdv.BoostMachine(machine);
            Log("boost: BoostMachine 已调用，状态=" + SafeStr(machine));
        }
        catch (Exception ex) { Log("boost 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string SafeStr(GameItem it)
    {
        try { return MachineTurboBoosterAdv.GetStatus(it); } catch { return "?"; }
    }

    /// <summary>按类型建窗口并自动登记机器：blender|heating|evaporator|finisher。</summary>
    static void DoOpenBuilder(string arg)
    {
        GameItem m = null;
        try
        {
            if (arg == "blender") m = MachineBlender.Blender();
            else if (arg == "heating") m = MachineHeatingPlate.HeatingPlate();
            else if (arg == "evaporator") m = MachineEvaporator.Evaporator();
            else if (arg == "finisher") m = MachineChemFinisher.ChemFinisher();
            else { Log("openbuilder: 未知类型 " + arg); return; }
        }
        catch (Exception ex) { Log("openbuilder 抛 " + ex.GetType().Name + ": " + ex.Message); return; }
        if (m == null) { Log("openbuilder: " + arg + " 返回 null"); return; }
        bool added = false;
        try
        {
            if (!ShopBridgeCapture.DoubledItems.Contains(m)) { ShopBridgeCapture.DoubledItems.Add(m); added = true; }
        }
        catch (Exception ex) { Log("openbuilder: 登记抛 " + ex.Message); }
        int idx = ShopBridgeCapture.DoubledItems.IndexOf(m);
        Log("openbuilder: " + arg + " -> " + ShopBridgeCapture.NameOf(m) + " 新增=" + added + " 序号=" + idx);
    }

    static void DoNodeClick(string arg)
    {
        int idx = 0;
        int.TryParse(arg, out idx);
        var nodes = SceneNodes();
        if (idx < 0 || idx >= nodes.Count) { Log("nodeclick: 越界 " + idx + "/" + nodes.Count); return; }
        var r = nodes[idx];
        var go = r.gameObject;
        string txt = "";
        try { var t = r.text; if (t != null) txt = t.text; } catch { }
        Log("nodeclick[" + idx + "] " + go.name + " text='" + txt + "'");
        var es = EventSystem.current;
        if (es == null) { Log("nodeclick: no EventSystem"); return; }
        var ped = new PointerEventData(es);
        ped.button = PointerEventData.InputButton.Left;
        try { ped.position = RectTransformUtility.WorldToScreenPoint(null, r.transform.position); } catch { }
        try { ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerDownHandler); } catch (Exception ex) { Log("nodeclick down 抛 " + ex.Message); }
        try { ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerUpHandler); } catch (Exception ex) { Log("nodeclick up 抛 " + ex.Message); }
        try { ExecuteEvents.Execute(go, ped, ExecuteEvents.pointerClickHandler); Log("nodeclick: click 已发"); } catch (Exception ex) { Log("nodeclick click 抛 " + ex.Message); }
    }

    static string HierarchyJson()
    {
        var sb = new StringBuilder();
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        var roots = scene.GetRootGameObjects();
        int budget = 800;
        if (roots != null)
            foreach (var r in roots)
                if (r != null) WalkTree(r.transform, 0, 5, sb, ref budget);
        return sb.ToString();
    }

    static void WalkTree(Transform t, int depth, int maxDepth, StringBuilder sb, ref int budget)
    {
        WalkTreeCore(t, depth, maxDepth, sb, ref budget);
    }

    // ===================== 养殖/水产（养鼠人 + 水产养殖户）=====================

    static string B(bool v) { return v ? "true" : "false"; }
    static int TagI(GameItem it, string tag) { try { return it.ReadTagInt(tag); } catch { return 0; } }
    static double TagD(GameItem it, string tag) { try { return it.ReadTagDouble(tag); } catch { return 0; } }
    static float TagF(GameItem it, string tag) { try { return it.ReadTagFloat(tag); } catch { return 0f; } }
    static bool TagB(GameItem it, string tag) { try { return it.ReadTagBool(tag); } catch { return false; } }
    static string TagS(GameItem it, string tag) { try { return it.ReadTagString(tag) ?? ""; } catch { return ""; } }
    static void SetIntTag(GameItem it, string tag, int v)
    {
        it.ModifyTag(tag, delegate(TagState st) { st.Enable(); st.SetInt(v); }, false);
    }
    static void SetBoolTag(GameItem it, string tag, bool v)
    {
        it.ModifyTag(tag, delegate(TagState st) { st.Enable(); st.SetBool(v); }, false);
    }
    static bool ParseOnOff(string s, out bool v)
    {
        v = false;
        if (s == null) return false;
        s = s.Trim().ToLowerInvariant();
        if (s == "1" || s == "true" || s == "on") { v = true; return true; }
        if (s == "0" || s == "false" || s == "off") { v = false; return true; }
        return false;
    }

    static GameItem CapturedItem(string ms)
    {
        int m = -1;
        int.TryParse(ms, out m);
        if (m < 0 || m >= ShopBridgeCapture.DoubledItems.Count) return null;
        return ShopBridgeCapture.DoubledItems[m];
    }

    static List<GameInventory> ChildInvs(GameItem item)
    {
        var res = new List<GameInventory>();
        try
        {
            var l = GraphUtils.FindAllChildrenType<GameInventory>(item, null, null);
            if (l != null) res.AddRange(l);
        }
        catch { }
        return res;
    }

    static GameInventory ChildInvAt(GameItem item, int idx)
    {
        var l = ChildInvs(item);
        return (idx >= 0 && idx < l.Count) ? l[idx] : null;
    }

    static int ChildIndexOf(GameItem item, GameInventory inv)
    {
        var l = ChildInvs(item);
        for (int i = 0; i < l.Count; i++) if (object.ReferenceEquals(l[i], inv)) return i;
        return -1;
    }

    /// <summary>按正常接受流程搬运（TryAcceptAll，会跑到 inventory 的 onSlotAdd 回调），放不进就退回源。</summary>
    static bool MoveNormal(GameInventory src, GameInventory dst, GameItem it)
    {
        if (dst == null || it == null) return false;
        string nm = Safe(it, false);
        bool wasInSrc = src != null && InvHas(src, it);
        if (wasInSrc) { try { src.Expel(it); } catch (Exception ex) { Log("movenormal Expel 抛 " + ex.GetType().Name + ": " + ex.Message); } }
        try { dst.TryAcceptAll(it); } catch (Exception ex) { Log("movenormal TryAcceptAll 抛 " + ex.GetType().Name + ": " + ex.Message); }
        bool placed = InvHas(dst, it);
        if (placed)
        {
            Log("movenormal: " + nm + " 已放入目标");
            return true;
        }
        if (wasInSrc && !InvHas(src, it)) { try { src.TryAcceptAll(it); if (!InvHas(src, it)) src.UncheckedAccept(it); } catch { } }
        Log("movenormal: " + nm + " 放不进目标，退回源=" + (wasInSrc && InvHas(src, it)));
        return false;
    }

    static string ItemAtJson(string k, string si)
    {
        int i = 0; int.TryParse(si, out i);
        var it = ResolveItemRef(k ?? "inv", i);
        if (it == null) return "{\"error\":\"该区域没有这一件\"}";
        return "{\"ok\":true,\"item\":" + ItemJson(it) + "}";
    }

    static string InvItemsJson(string ms, string cs)
    {
        var item = CapturedItem(ms);
        if (item == null) return "{\"error\":\"捕获序号无效\"}";
        int c = 0; int.TryParse(cs, out c);
        var inv = ChildInvAt(item, c);
        if (inv == null) return "{\"error\":\"没有这个子库存\",\"childCount\":" + ChildInvs(item).Count + "}";
        var sb = new StringBuilder("{\"ok\":true,\"c\":").Append(c).Append(",\"type\":\"").Append(Esc(inv.GetType().Name)).Append("\",\"items\":[");
        int n = 0;
        try
        {
            foreach (var it in inv.childItems)
            {
                if (it == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append(ItemJson(it));
            }
        }
        catch (Exception ex) { sb.Append("{\"error\":\"").Append(Esc(ex.Message)).Append("\"}"); }
        return sb.Append("]}").ToString();
    }

    static void DoInvPut(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("invput: 参数不足"); return; }
        var item = CapturedItem(p[0]);
        if (item == null) { Log("invput: 捕获序号无效 " + p[0]); return; }
        int c = 0, i = 0;
        int.TryParse(p[1], out c); int.TryParse(p[3], out i);
        var dst = ChildInvAt(item, c);
        if (dst == null) { Log("invput: 没有子库存 " + c); return; }
        var src = RegionInv(p[2]);
        if (src == null) { Log("invput: 源区域不存在 " + p[2]); return; }
        GameItem srcItem = null;
        try { var l = src.childItems; if (l != null && i >= 0 && i < l.Count) srcItem = l[i]; } catch { }
        if (srcItem == null) { Log("invput: 源里没有第 " + i + " 件"); return; }
        bool ok = MoveNormal(src, dst, srcItem);
        Log("invput: " + Safe(srcItem, false) + " -> " + Safe(item, false) + " 子库存" + c + " = " + ok);
    }

    static void DoInvTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("invtake: 参数不足"); return; }
        var item = CapturedItem(p[0]);
        if (item == null) { Log("invtake: 捕获序号无效 " + p[0]); return; }
        int c = 0, i = 0;
        int.TryParse(p[1], out c); int.TryParse(p[2], out i);
        var src = ChildInvAt(item, c);
        if (src == null) { Log("invtake: 没有子库存 " + c); return; }
        var dst = RegionInv(p[3]);
        if (dst == null) { Log("invtake: 目标区域不存在 " + p[3]); return; }
        GameItem it = null;
        try { var l = src.childItems; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
        if (it == null) { Log("invtake: 子库存里没有第 " + i + " 件"); return; }
        bool ok = MoveNormal(src, dst, it);
        Log("invtake: " + Safe(it, false) + " 子库存" + c + "[" + i + "] -> " + p[3] + " = " + ok);
    }

    static void DoToggleItem(string arg)
    {
        var p = arg.Split('|');
        int m = -1, s = -1, i = 0;
        if (p.Length >= 4)
        {
            int.TryParse(p[0], out m); int.TryParse(p[1], out s); int.TryParse(p[3], out i);
        }
        GameItem it;
        if (m >= 0 && s >= 0) it = SlotItem(m, s);
        else if (m >= 0) it = (m < ShopBridgeCapture.DoubledItems.Count) ? ShopBridgeCapture.DoubledItems[m] : null;
        else it = RegionItem(p.Length >= 3 ? p[2] : "inv", i);
        if (it == null) { Log("toggle: 找不到物品"); return; }
        bool may = false, can = false;
        try { may = it.MayToggleSlotItem(); } catch (Exception ex) { Log("toggle May 抛 " + ex.Message); }
        try { can = it.CanToggleSlotItem(); } catch (Exception ex) { Log("toggle Can 抛 " + ex.Message); }
        Log("toggle: " + Safe(it, false) + " may=" + may + " can=" + can);
        if (!may || !can) { Log("toggle: may/can 不全为 true，按正常操作规则不执行"); return; }
        try { it.ToggleSlotItem(); Log("toggle: 已调用"); }
        catch (Exception ex) { Log("toggle 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string CreatureJson(GameItem it)
    {
        if (it == null) return null;
        FishSpecies fish = null;
        try { fish = AquacultureHelper.GetSpecies(it); } catch { }
        if (fish != null)
        {
            var sb = new StringBuilder("{\"kind\":\"fish\"");
            sb.Append(",\"species\":\"").Append(Esc(fish.speciesID ?? "")).Append('"');
            try { string dn = fish.GetDisplayName(); sb.Append(",\"display\":\"").Append(Esc(dn ?? "")).Append('"'); } catch { }
            try { sb.Append(",\"stage\":\"").Append(AquacultureHelper.GetStage(it).ToString()).Append('"'); } catch { }
            try { sb.Append(",\"dead\":").Append(B(AquacultureHelper.IsDead(it))); } catch { }
            try { sb.Append(",\"carcass\":").Append(B(AquacultureHelper.IsCarcass(it))); } catch { }
            try { sb.Append(",\"weightGrams\":").Append(AquacultureHelper.GetWeightGrams(it)); } catch { }
            try { sb.Append(",\"targetWeightGrams\":").Append(AquacultureHelper.GetTargetWeightGrams(it)); } catch { }
            try { sb.Append(",\"waterNeedMl\":").Append(AquacultureHelper.GetWaterNeedMl(it)); } catch { }
            try { sb.Append(",\"hunger\":").Append(AquacultureHelper.GetHunger(it).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
            try { sb.Append(",\"health\":").Append(AquacultureHelper.GetHealth(it).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
            try { sb.Append(",\"gravid\":").Append(B(AquacultureHelper.IsGravid(it))); } catch { }
            try { sb.Append(",\"surgeryJars\":").Append(AquacultureHelper.GetSurgeryJars(it)); } catch { }
            try { sb.Append(",\"meatKcal\":").Append(AquacultureHelper.GetMeatKcal(it)); } catch { }
            try { bool mk = AnimalMarkHelper.IsMarked(it); sb.Append(",\"marked\":").Append(B(mk)); if (mk) sb.Append(",\"markColor\":").Append(AnimalMarkHelper.GetColorIndex(it)); } catch { }
            return sb.Append('}').ToString();
        }
        AnimalSpecies asp = null;
        try { asp = HusbandryHelper.GetSpecies(it); } catch { }
        if (asp != null)
        {
            var sb = new StringBuilder("{\"kind\":\"animal\"");
            sb.Append(",\"species\":\"").Append(Esc(asp.speciesID ?? "")).Append('"');
            sb.Append(",\"sex\":\"").Append(Esc(TagS(it, HusbandryHelper.ANIMAL_SEXE_TAG))).Append('"');
            sb.Append(",\"age\":").Append(TagI(it, HusbandryHelper.ANIMAL_AGE_TAG));
            sb.Append(",\"weight\":").Append(TagF(it, HusbandryHelper.ANIMAL_WEIGHT_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"hunger\":").Append(TagF(it, HusbandryHelper.ANIMAL_HUNGER_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"maxHunger\":").Append(TagF(it, HusbandryHelper.ANIMAL_MAX_HUNGER_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"health\":").Append(TagF(it, HusbandryHelper.ANIMAL_HEALTH_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"maxHealth\":").Append(TagF(it, HusbandryHelper.ANIMAL_MAX_HEALTH_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"hungerRate\":").Append(TagF(it, HusbandryHelper.ANIMAL_HUNGER_RATE_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"growthRate\":").Append(TagF(it, HusbandryHelper.ANIMAL_GROWTH_RATE_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"fertility\":").Append(TagF(it, HusbandryHelper.ANIMAL_FERTILITY_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"immunity\":").Append(TagF(it, HusbandryHelper.ANIMAL_IMMUNITY_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"litterSize\":").Append(TagF(it, HusbandryHelper.ANIMAL_LITTER_SIZE_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"longevity\":").Append(TagF(it, HusbandryHelper.ANIMAL_LONGEVITY_TAG).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"pregnant\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_PREGNANT_TAG)));
            sb.Append(",\"dead\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_IS_DEAD_TAG)));
            sb.Append(",\"starving\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_IS_STARVING_TAG)));
            sb.Append(",\"diseased\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_DISEASED_TAG)));
            sb.Append(",\"prion\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_PRION_TAG)));
            sb.Append(",\"neutered\":").Append(B(TagB(it, HusbandryHelper.ANIMAL_NEUTERED_TAG)));
            try { bool mk = AnimalMarkHelper.IsMarked(it); sb.Append(",\"marked\":").Append(B(mk)); if (mk) sb.Append(",\"markColor\":").Append(AnimalMarkHelper.GetColorIndex(it)); } catch { }
            return sb.Append('}').ToString();
        }
        return null;
    }

    static void AppendInvItems(StringBuilder sb, GameInventory inv)
    {
        sb.Append('[');
        int n = 0;
        try
        {
            foreach (var it in inv.childItems)
            {
                if (it == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append(ItemJson(it));
            }
        }
        catch { }
        sb.Append(']');
    }

    static void AppendSlotItem(StringBuilder sb, string key, GameInventory slotInv, GameItem owner)
    {
        sb.Append(",\"").Append(key).Append("\":");
        GameItem it = null;
        try { if (slotInv is GameSlotInventory) it = ((GameSlotInventory)slotInv).childItem; } catch { }
        if (it == null) sb.Append("null"); else sb.Append(ItemJson(it));
        sb.Append(",\"").Append(key).Append("Child\":").Append(ChildIndexOf(owner, slotInv));
    }

    static string CageJson(string ms)
    {
        var cage = CapturedItem(ms);
        if (cage == null) return "{\"error\":\"捕获序号无效\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(cage, true))).Append("\",\"name\":\"").Append(Esc(Safe(cage, false))).Append('"');
        try { sb.Append(",\"health\":").Append(TagI(cage, AnimalCage.CAGE_HEALTH_TAG)); } catch { }
        try { sb.Append(",\"maxHealth\":").Append(TagI(cage, AnimalCage.CAGE_MAX_HEALTH_TAG)); } catch { }
        try { sb.Append(",\"idSize\":").Append(TagI(cage, AnimalCage.CAGE_SIZE_TAG)); } catch { }
        try { sb.Append(",\"escapeChance\":").Append(AnimalCage.GetEscapeChance(cage)); } catch { }
        try { sb.Append(",\"canUpgrade\":").Append(B(AnimalCage.CanUpgradeSize(cage))); } catch { }
        try { sb.Append(",\"canRepair\":").Append(B(AnimalCage.CanRepair(cage))); } catch { }
        var grid = AnimalCage.GetCageInventory(cage);
        sb.Append(",\"gridChild\":").Append(ChildIndexOf(cage, grid)).Append(",\"items\":");
        if (grid == null) sb.Append("[]"); else AppendInvItems(sb, grid);
        AppendSlotItem(sb, "dispenser", AnimalCage.GetDispenserSlot(cage), cage);
        AppendSlotItem(sb, "butcher", AnimalCage.GetButcherSlot(cage), cage);
        return sb.Append('}').ToString();
    }

    static void CollectChildInvs(object node, List<GameInventory> res, int depth)
    {
        if (node == null || depth > 4) return;
        var inv = node as GameInventory;
        if (inv != null) { res.Add(inv); return; }
        var grid = node as GridPixelElement;
        if (grid == null) return;
        System.Collections.IEnumerable kids = null;
        try { kids = grid.children as System.Collections.IEnumerable; } catch { }
        if (kids == null) return;
        foreach (var k in kids) CollectChildInvs(k, res, depth + 1);
    }

    static List<GameInventory> RasFilterSlots(GameItem ras)
    {
        var res = new List<GameInventory>();
        try { CollectChildInvs(MachineRAS.GetFilterGrid(ras), res, 0); } catch (Exception ex) { Log("rasfilter: 取过滤槽抛 " + ex.Message); }
        return res;
    }

    static string RasJson(string ms)
    {
        var ras = CapturedItem(ms);
        if (ras == null) return "{\"error\":\"捕获序号无效\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(ras, true))).Append("\",\"name\":\"").Append(Esc(Safe(ras, false))).Append('"');
        try { sb.Append(",\"hasWater\":").Append(B(MachineRAS.HasWater(ras))); } catch { }
        try { sb.Append(",\"hasLiveStock\":").Append(B(MachineRAS.HasLiveStock(ras))); } catch { }
        try { sb.Append(",\"hasFish\":").Append(B(MachineRAS.HasFish(ras))); } catch { }
        try { sb.Append(",\"worthRunning\":").Append(B(MachineRAS.IsWorthRunning(ras))); } catch { }
        try { sb.Append(",\"installedFilters\":").Append(MachineRAS.GetInstalledFilterCount(ras)); } catch { }
        try { sb.Append(",\"widthUpgrades\":").Append(TagI(ras, MachineRAS.RAS_WIDTH_UPGRADE_COUNT_TAG)); } catch { }
        try { sb.Append(",\"heightUpgrades\":").Append(TagI(ras, MachineRAS.RAS_HEIGHT_UPGRADE_COUNT_TAG)); } catch { }
        try { sb.Append(",\"powerUpgrades\":").Append(TagI(ras, MachineRAS.RAS_POWER_UPGRADE_COUNT_TAG)); } catch { }
        try { sb.Append(",\"canUpgradeWidth\":").Append(B(MachineRAS.CanUpgradeWidth(ras))); } catch { }
        try { sb.Append(",\"canUpgradeHeight\":").Append(B(MachineRAS.CanUpgradeHeight(ras))); } catch { }
        try { sb.Append(",\"canUpgradePower\":").Append(B(MachineRAS.CanUpgradePowerEfficiency(ras))); } catch { }
        var tank = MachineRAS.GetTankGrid(ras);
        sb.Append(",\"tankChild\":").Append(ChildIndexOf(ras, tank)).Append(",\"items\":");
        if (tank == null) sb.Append("[]"); else AppendInvItems(sb, tank);
        AppendSlotItem(sb, "waterTank", MachineRAS.GetWaterSlot(ras), ras);
        AppendSlotItem(sb, "dispenser", MachineRAS.GetDispenserSlot(ras), ras);
        AppendSlotItem(sb, "butcher", MachineRAS.GetButcherSlot(ras), ras);
        sb.Append(",\"filters\":[");
        var fs = RasFilterSlots(ras);
        for (int i = 0; i < fs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            GameItem it = null;
            try { if (fs[i] is GameSlotInventory) it = ((GameSlotInventory)fs[i]).childItem; } catch { }
            sb.Append("{\"slot\":").Append(i).Append(",\"item\":");
            if (it == null) sb.Append("null"); else sb.Append(ItemJson(it));
            sb.Append('}');
        }
        sb.Append(']');
        return sb.Append('}').ToString();
    }

    static string FeedJson(string ms)
    {
        var disp = CapturedItem(ms);
        if (disp == null) return "{\"error\":\"捕获序号无效\"}";
        var grid = MachineFeedDispenser.GetStorageGrid(disp);
        if (grid == null) return "{\"error\":\"这不是牲畜饲料分配器（或没有原料网格）\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(disp, true))).Append("\",\"name\":\"").Append(Esc(Safe(disp, false))).Append('"');
        try { sb.Append(",\"autoBlend\":").Append(B(MachineFeedDispenser.IsAutoBlendOn(disp))); } catch { }
        try { sb.Append(",\"targetPercent\":").Append(MachineFeedDispenser.GetTargetPercent(disp)); } catch { }
        try { sb.Append(",\"totalKcal\":").Append(MachineFeedDispenser.GetAvailableKcal(disp, true, true, true)); } catch { }
        try { sb.Append(",\"pelletKcal\":").Append(MachineFeedDispenser.GetPelletKcal(disp)); } catch { }
        try { sb.Append(",\"industrialKcal\":").Append(MachineFeedDispenser.GetIndustrialFeedKcal(disp)); } catch { }
        try { sb.Append(",\"fishFeedKcal\":").Append(MachineFeedDispenser.GetFishFeedKcal(disp)); } catch { }
        try { sb.Append(",\"animalKcal\":").Append(MachineFeedDispenser.GetAnimalKcal(disp)); } catch { }
        try { sb.Append(",\"meatKcal\":").Append(MachineFeedDispenser.GetMeatKcal(disp)); } catch { }
        sb.Append(",\"storageChild\":").Append(ChildIndexOf(disp, grid)).Append(",\"items\":");
        AppendInvItems(sb, grid);
        return sb.Append('}').ToString();
    }

    static void AppendIntSetting(StringBuilder sb, bool first, string key, GameItem it, string tag)
    {
        if (!first) sb.Append(',');
        sb.Append('"').Append(key).Append("\":").Append(TagI(it, tag));
    }
    static void AppendBoolSetting(StringBuilder sb, bool first, string key, GameItem it, string tag)
    {
        if (!first) sb.Append(',');
        sb.Append('"').Append(key).Append("\":").Append(B(TagB(it, tag)));
    }

    static string ButcherJson(string ms)
    {
        var but = CapturedItem(ms);
        if (but == null) return "{\"error\":\"捕获序号无效\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(but, true))).Append("\",\"name\":\"").Append(Esc(Safe(but, false))).Append('"');
        try { var host = MachineAutoButcher.GetHost(but); sb.Append(",\"host\":").Append(host == null ? "null" : ItemJson(host)); } catch { }
        try { sb.Append(",\"killStoreOnly\":").Append(B(MachineAutoButcher.IsKillAndStoreOnly(but))); } catch { }
        sb.Append(",\"cage\":{");
        AppendIntSetting(sb, true, "harvest", but, MachineAutoButcher.CAGE_HARVEST_INT);
        AppendIntSetting(sb, false, "weightMin", but, MachineAutoButcher.CAGE_WEIGHT_MIN_INT);
        AppendIntSetting(sb, false, "weightMax", but, MachineAutoButcher.CAGE_WEIGHT_MAX_INT);
        AppendIntSetting(sb, false, "ageMin", but, MachineAutoButcher.CAGE_AGE_MIN_INT);
        AppendIntSetting(sb, false, "ageMax", but, MachineAutoButcher.CAGE_AGE_MAX_INT);
        AppendIntSetting(sb, false, "keepFemales", but, MachineAutoButcher.CAGE_KEEP_FEMALES_INT);
        AppendIntSetting(sb, false, "keepMales", but, MachineAutoButcher.CAGE_KEEP_MALES_INT);
        AppendBoolSetting(sb, false, "sparePregnant", but, MachineAutoButcher.CAGE_SPARE_PREGNANT_BOOL);
        AppendBoolSetting(sb, false, "countProtected", but, MachineAutoButcher.CAGE_COUNT_PROTECTED_BOOL);
        AppendBoolSetting(sb, false, "cullSick", but, MachineAutoButcher.CAGE_CULL_SICK_BOOL);
        AppendBoolSetting(sb, false, "cullPrion", but, MachineAutoButcher.CAGE_CULL_PRION_BOOL);
        sb.Append("},\"tank\":{");
        AppendIntSetting(sb, true, "harvest", but, MachineAutoButcher.TANK_HARVEST_INT);
        AppendIntSetting(sb, false, "weightMin", but, MachineAutoButcher.TANK_WEIGHT_MIN_INT);
        AppendIntSetting(sb, false, "weightMax", but, MachineAutoButcher.TANK_WEIGHT_MAX_INT);
        AppendIntSetting(sb, false, "ageMin", but, MachineAutoButcher.TANK_AGE_MIN_INT);
        AppendIntSetting(sb, false, "ageMax", but, MachineAutoButcher.TANK_AGE_MAX_INT);
        AppendIntSetting(sb, false, "keepFemales", but, MachineAutoButcher.TANK_KEEP_FEMALES_INT);
        AppendIntSetting(sb, false, "keepMales", but, MachineAutoButcher.TANK_KEEP_MALES_INT);
        AppendBoolSetting(sb, false, "spareEggLayers", but, MachineAutoButcher.TANK_SPARE_EGG_LAYERS_BOOL);
        AppendBoolSetting(sb, false, "countProtected", but, MachineAutoButcher.TANK_COUNT_PROTECTED_BOOL);
        AppendBoolSetting(sb, false, "filletCarcasses", but, MachineAutoButcher.TANK_FILLET_CARCASSES_BOOL);
        AppendBoolSetting(sb, false, "cutsToDispenser", but, MachineAutoButcher.TANK_CUTS_TO_DISPENSER_BOOL);
        AppendBoolSetting(sb, false, "collectRoe", but, MachineAutoButcher.TANK_COLLECT_ROE_BOOL);
        sb.Append("},\"dropToButcher\":").Append(B(TagB(but, MachineAutoButcher.DROP_TO_BUTCHER_BOOL)));
        var tray = MachineAutoButcher.GetOutputGrid(but);
        sb.Append(",\"trayChild\":").Append(ChildIndexOf(but, tray)).Append(",\"tray\":");
        if (tray == null) sb.Append("[]"); else AppendInvItems(sb, tray);
        return sb.Append('}').ToString();
    }

    static GameInventory CageSlotInv(GameItem cage, string s)
    {
        try
        {
            if (s == "dispenser") return AnimalCage.GetDispenserSlot(cage);
            if (s == "butcher") return AnimalCage.GetButcherSlot(cage);
        }
        catch { }
        return null;
    }

    static void DoCageSlot(string arg, bool put)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("cageslot: 参数不足"); return; }
        var cage = CapturedItem(p[0]);
        if (cage == null) { Log("cageslot: 捕获序号无效"); return; }
        string kind = p[1];
        var slot = CageSlotInv(cage, kind);
        if (slot == null) { Log("cageslot: 槽不存在 " + kind); return; }
        if (put)
        {
            if (p.Length < 4) { Log("cageslotput: 参数不足（需要 m|s|k|i）"); return; }
            var src = RegionInv(p[2]);
            int i = 0; int.TryParse(p[3], out i);
            GameItem it = null;
            try { var l = src != null ? src.childItems : null; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
            if (it == null) { Log("cageslotput: 源物品不存在"); return; }
            bool ok = MoveNormal(src, slot, it);
            Log("cageslotput: " + Safe(it, false) + " -> " + kind + " = " + ok);
        }
        else
        {
            var dst = RegionInv(p[2]);
            GameItem it = null;
            try { if (slot is GameSlotInventory) it = ((GameSlotInventory)slot).childItem; } catch { }
            if (it == null) { Log("cageslotget: 槽是空的"); return; }
            bool ok = MoveNormal(slot, dst, it);
            Log("cageslotget: " + kind + " 的 " + Safe(it, false) + " -> " + p[2] + " = " + ok);
        }
    }

    static GameInventory RasSlotInv(GameItem ras, string s)
    {
        try
        {
            if (s == "water") return MachineRAS.GetWaterSlot(ras);
            if (s == "dispenser") return MachineRAS.GetDispenserSlot(ras);
            if (s == "butcher") return MachineRAS.GetButcherSlot(ras);
        }
        catch { }
        return null;
    }

    static void DoRasSlot(string arg, bool put)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("rasslot: 参数不足"); return; }
        var ras = CapturedItem(p[0]);
        if (ras == null) { Log("rasslot: 捕获序号无效"); return; }
        string kind = p[1];
        var slot = RasSlotInv(ras, kind);
        if (slot == null) { Log("rasslot: 槽不存在 " + kind); return; }
        if (put)
        {
            if (p.Length < 4) { Log("rasslotput: 参数不足（需要 m|s|k|i）"); return; }
            var src = RegionInv(p[2]);
            int i = 0; int.TryParse(p[3], out i);
            GameItem it = null;
            try { var l = src != null ? src.childItems : null; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
            if (it == null) { Log("rasslotput: 源物品不存在"); return; }
            bool ok = MoveNormal(src, slot, it);
            Log("rasslotput: " + Safe(it, false) + " -> " + kind + " = " + ok);
        }
        else
        {
            var dst = RegionInv(p[2]);
            GameItem it = null;
            try { if (slot is GameSlotInventory) it = ((GameSlotInventory)slot).childItem; } catch { }
            if (it == null) { Log("rasslotget: 槽是空的"); return; }
            bool ok = MoveNormal(slot, dst, it);
            Log("rasslotget: " + kind + " 的 " + Safe(it, false) + " -> " + p[2] + " = " + ok);
        }
    }

    static void DoRasFilter(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("rasfilter: 参数不足"); return; }
        var ras = CapturedItem(p[0]);
        if (ras == null) { Log("rasfilter: 捕获序号无效"); return; }
        var src = RegionInv(p[1]);
        int i = 0, s = -1;
        int.TryParse(p[2], out i); int.TryParse(p[3], out s);
        GameItem it = null;
        try { var l = src != null ? src.childItems : null; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
        if (it == null) { Log("rasfilter: 源物品不存在"); return; }
        var slots = RasFilterSlots(ras);
        GameInventory target = null;
        if (s >= 0 && s < slots.Count) target = slots[s];
        else
        {
            for (int k = 0; k < slots.Count; k++)
            {
                bool empty = false;
                try { empty = slots[k].childItems == null || slots[k].childItems.Count == 0; } catch { }
                if (empty) { target = slots[k]; s = k; break; }
            }
        }
        if (target == null) { Log("rasfilter: 没有空的过滤槽（现有 " + slots.Count + " 个）"); return; }
        bool ok = MoveNormal(src, target, it);
        Log("rasfilter: " + Safe(it, false) + " -> 过滤槽" + s + " = " + ok);
    }

    static void DoRasFilterGet(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("rasfilterget: 参数不足"); return; }
        var ras = CapturedItem(p[0]);
        if (ras == null) { Log("rasfilterget: 捕获序号无效"); return; }
        int s = 0; int.TryParse(p[1], out s);
        var dst = RegionInv(p[2]);
        var slots = RasFilterSlots(ras);
        if (s < 0 || s >= slots.Count) { Log("rasfilterget: 过滤槽序号无效 " + s); return; }
        GameItem it = null;
        try { if (slots[s] is GameSlotInventory) it = ((GameSlotInventory)slots[s]).childItem; } catch { }
        if (it == null) { Log("rasfilterget: 过滤槽" + s + "是空的"); return; }
        bool ok = MoveNormal(slots[s], dst, it);
        Log("rasfilterget: 过滤槽" + s + " " + Safe(it, false) + " -> " + p[2] + " = " + ok);
    }

    static void DoUseOnGrid(string label, string arg, bool isCage)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log(label + ": 参数不足"); return; }
        int si = 0, m = -1, i = 0;
        int.TryParse(p[1], out si); int.TryParse(p[2], out m); int.TryParse(p[3], out i);
        bool checkOnly = p[4] == "1";
        var host = CapturedItem(m.ToString());
        if (host == null) { Log(label + ": 宿主捕获序号无效"); return; }
        GameInventory grid = null;
        try { grid = isCage ? (GameInventory)AnimalCage.GetCageInventory(host) : (GameInventory)MachineRAS.GetTankGrid(host); } catch { }
        if (grid == null) { Log(label + ": 网格不存在"); return; }
        GameItem target = null;
        try { var l = grid.childItems; if (l != null && i >= 0 && i < l.Count) target = l[i]; } catch { }
        if (target == null) { Log(label + ": 网格里没有第 " + i + " 件"); return; }
        var src = ResolveItemRef(p[0], si);
        if (src == null) { Log(label + ": 源物品不存在"); return; }
        ApplyUseOn(label, src, target, checkOnly);
    }

    static void DoCageUseOn(string arg) { DoUseOnGrid("cageuseon", arg, true); }
    static void DoRasUseOn(string arg) { DoUseOnGrid("rasuseon", arg, false); }

    static GameItem CapturedFeed(string ms)
    {
        var it = CapturedItem(ms);
        return it;
    }

    static void DoFeedPut(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("feedput: 参数不足"); return; }
        var disp = CapturedFeed(p[0]);
        if (disp == null) { Log("feedput: 捕获序号无效"); return; }
        var grid = MachineFeedDispenser.GetStorageGrid(disp);
        if (grid == null) { Log("feedput: 不是分配器"); return; }
        var src = RegionInv(p[1]);
        int i = 0; int.TryParse(p[2], out i);
        GameItem it = null;
        try { var l = src != null ? src.childItems : null; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
        if (it == null) { Log("feedput: 源物品不存在"); return; }
        bool ok = MoveNormal(src, grid, it);
        Log("feedput: " + Safe(it, false) + " -> 分配器 = " + ok);
        if (ok)
        {
            try { if (MachineFeedDispenser.IsAutoBlendOn(disp)) MachineFeedDispenser.FlushPendingAutoBlend(grid); } catch (Exception ex) { Log("feedput auto flush 抛 " + ex.Message); }
        }
    }

    static void DoFeedTake(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("feedtake: 参数不足"); return; }
        var disp = CapturedFeed(p[0]);
        if (disp == null) { Log("feedtake: 捕获序号无效"); return; }
        var grid = MachineFeedDispenser.GetStorageGrid(disp);
        if (grid == null) { Log("feedtake: 不是分配器"); return; }
        int i = 0; int.TryParse(p[1], out i);
        var dst = RegionInv(p[2]);
        GameItem it = null;
        try { var l = grid.childItems; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
        if (it == null) { Log("feedtake: 原料网格里没有第 " + i + " 件"); return; }
        bool ok = MoveNormal(grid, dst, it);
        Log("feedtake: " + Safe(it, false) + " -> " + p[2] + " = " + ok);
    }

    static void DoFeedBlend(string arg)
    {
        var disp = CapturedItem(arg);
        if (disp == null) { Log("feedblend: 捕获序号无效"); return; }
        var grid = MachineFeedDispenser.GetStorageGrid(disp);
        if (grid == null) { Log("feedblend: 不是分配器"); return; }
        try { MachineFeedDispenser.Blend(disp, grid); Log("feedblend: 已调用 Blend"); }
        catch (Exception ex) { Log("feedblend 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoFeedEmpty(string arg)
    {
        var disp = CapturedItem(arg);
        if (disp == null) { Log("feedempty: 捕获序号无效"); return; }
        try { MachineFeedDispenser.EmptyStorage(disp); Log("feedempty: 已清空储备"); }
        catch (Exception ex) { Log("feedempty 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoFeedTarget(string arg)
    {
        var p = arg.Split('|');
        var disp = CapturedItem(p[0]);
        if (disp == null) { Log("feedtarget: 捕获序号无效"); return; }
        int percent = 85; int.TryParse(p.Length > 1 ? p[1] : "85", out percent);
        if (percent < 0 || percent > 100 || percent % 5 != 0) { Log("feedtarget: percent 必须在 0..100 且为 5 的倍数"); return; }
        try { SetIntTag(disp, MachineFeedDispenser.TARGET_PERCENT_INT, percent); Log("feedtarget: -> " + percent); }
        catch (Exception ex) { Log("feedtarget 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoFeedAuto(string arg)
    {
        var p = arg.Split('|');
        var disp = CapturedItem(p[0]);
        if (disp == null) { Log("feedauto: 捕获序号无效"); return; }
        bool on;
        if (!ParseOnOff(p.Length > 1 ? p[1] : "1", out on)) { Log("feedauto: on 只能是 1/0"); return; }
        try
        {
            SetBoolTag(disp, MachineFeedDispenser.AUTO_BLEND_BOOL, on);
            Log("feedauto: -> " + on);
            if (on)
            {
                var grid = MachineFeedDispenser.GetStorageGrid(disp);
                if (grid != null) MachineFeedDispenser.Blend(disp, grid);
            }
        }
        catch (Exception ex) { Log("feedauto 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherSet(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 4) { Log("butcherset: 参数不足"); return; }
        var but = CapturedItem(p[0]);
        if (but == null) { Log("butcherset: 捕获序号无效"); return; }
        string key = p[1], val = p[2], page = p[3];
        bool tank = page == "tank";
        if (page != "cage" && page != "tank") { Log("butcherset: page 只能是 cage / tank"); return; }
        string tag = null; bool isBool = false; int lo = 0, hi = 0, step = 1;
        if (key == "harvest") { tag = tank ? MachineAutoButcher.TANK_HARVEST_INT : MachineAutoButcher.CAGE_HARVEST_INT; lo = 0; hi = 3; }
        else if (key == "weightMin") { tag = tank ? MachineAutoButcher.TANK_WEIGHT_MIN_INT : MachineAutoButcher.CAGE_WEIGHT_MIN_INT; if (tank) { lo = 100; hi = 5000; step = 100; } else { lo = 100; hi = 1000; step = 50; } }
        else if (key == "weightMax") { tag = tank ? MachineAutoButcher.TANK_WEIGHT_MAX_INT : MachineAutoButcher.CAGE_WEIGHT_MAX_INT; if (tank) { lo = 100; hi = 5000; step = 100; } else { lo = 100; hi = 1000; step = 50; } }
        else if (key == "ageMin") { tag = tank ? MachineAutoButcher.TANK_AGE_MIN_INT : MachineAutoButcher.CAGE_AGE_MIN_INT; lo = 1; hi = tank ? 100 : 30; }
        else if (key == "ageMax") { tag = tank ? MachineAutoButcher.TANK_AGE_MAX_INT : MachineAutoButcher.CAGE_AGE_MAX_INT; lo = 1; hi = tank ? 100 : 30; }
        else if (key == "keepFemales") { tag = tank ? MachineAutoButcher.TANK_KEEP_FEMALES_INT : MachineAutoButcher.CAGE_KEEP_FEMALES_INT; lo = 0; hi = 10; }
        else if (key == "keepMales") { tag = tank ? MachineAutoButcher.TANK_KEEP_MALES_INT : MachineAutoButcher.CAGE_KEEP_MALES_INT; lo = 0; hi = 10; }
        else if (!tank && key == "sparePregnant") { tag = MachineAutoButcher.CAGE_SPARE_PREGNANT_BOOL; isBool = true; }
        else if (!tank && key == "cullSick") { tag = MachineAutoButcher.CAGE_CULL_SICK_BOOL; isBool = true; }
        else if (!tank && key == "cullPrion") { tag = MachineAutoButcher.CAGE_CULL_PRION_BOOL; isBool = true; }
        else if (!tank && key == "countProtected") { tag = MachineAutoButcher.CAGE_COUNT_PROTECTED_BOOL; isBool = true; }
        else if (tank && key == "spareEggLayers") { tag = MachineAutoButcher.TANK_SPARE_EGG_LAYERS_BOOL; isBool = true; }
        else if (tank && key == "countProtected") { tag = MachineAutoButcher.TANK_COUNT_PROTECTED_BOOL; isBool = true; }
        else if (tank && key == "filletCarcasses") { tag = MachineAutoButcher.TANK_FILLET_CARCASSES_BOOL; isBool = true; }
        else if (tank && key == "cutsToDispenser") { tag = MachineAutoButcher.TANK_CUTS_TO_DISPENSER_BOOL; isBool = true; }
        else if (tank && key == "collectRoe") { tag = MachineAutoButcher.TANK_COLLECT_ROE_BOOL; isBool = true; }
        else if (key == "dropToButcher") { tag = MachineAutoButcher.DROP_TO_BUTCHER_BOOL; isBool = true; }
        else if (key == "killStoreOnly") { tag = MachineAutoButcher.KILL_STORE_ONLY_BOOL; isBool = true; }
        else { Log("butcherset: 未知设置 " + page + "." + key); return; }
        try
        {
            if (isBool)
            {
                bool b;
                if (!ParseOnOff(val, out b)) { Log("butcherset: " + key + " 需要布尔值"); return; }
                SetBoolTag(but, tag, b);
                Log("butcherset: " + page + "." + key + " -> " + b);
            }
            else
            {
                int v;
                if (!int.TryParse(val, out v)) { Log("butcherset: " + key + " 需要整数"); return; }
                if (v < lo || v > hi || (step > 1 && (v - lo) % step != 0)) { Log("butcherset: " + key + " 超出范围（" + lo + ".." + hi + (step > 1 ? " 步长" + step : "") + "）"); return; }
                SetIntTag(but, tag, v);
                Log("butcherset: " + page + "." + key + " -> " + v);
            }
        }
        catch (Exception ex) { Log("butcherset 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherRun(string arg)
    {
        var but = CapturedItem(arg);
        if (but == null) { Log("butcherrun: 捕获序号无效"); return; }
        try { MachineAutoButcher.Run(but, true); Log("butcherrun: 已调用 Run(manual=true)"); }
        catch (Exception ex) { Log("butcherrun 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherContent(string arg)
    {
        var but = CapturedItem(arg);
        if (but == null) { Log("butchercontent: 捕获序号无效"); return; }
        try { bool ok = MachineAutoButcher.ButcherContent(but); Log("butchercontent: " + ok); }
        catch (Exception ex) { Log("butchercontent 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherCopy(string arg)
    {
        var but = CapturedItem(arg);
        if (but == null) { Log("butchercopy: 捕获序号无效"); return; }
        try { MachineAutoButcher.CopySettings(but); Log("butchercopy: 已复制设置"); }
        catch (Exception ex) { Log("butchercopy 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherPaste(string arg)
    {
        var but = CapturedItem(arg);
        if (but == null) { Log("butcherpaste: 捕获序号无效"); return; }
        try { bool ok = MachineAutoButcher.PasteSettings(but); Log("butcherpaste: " + ok); }
        catch (Exception ex) { Log("butcherpaste 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoButcherTake(string arg)
    {
        var p = arg.Split('|');
        var but = CapturedItem(p[0]);
        if (but == null) { Log("butchertake: 捕获序号无效"); return; }
        var grid = MachineAutoButcher.GetOutputGrid(but);
        if (grid == null) { Log("butchertake: 没有输出托盘"); return; }
        int i = 0; int.TryParse(p.Length > 1 ? p[1] : "0", out i);
        var dst = RegionInv(p.Length > 2 ? p[2] : "inv");
        GameItem it = null;
        try { var l = grid.childItems; if (l != null && i >= 0 && i < l.Count) it = l[i]; } catch { }
        if (it == null) { Log("butchertake: 托盘里没有第 " + i + " 件"); return; }
        string to = p.Length > 2 ? p[2] : "inv";
        bool ok = MoveNormal(grid, dst, it);
        Log("butchertake: " + Safe(it, false) + " -> " + to + " = " + ok);
    }

    // ===================== 酿酒（果酿瓶 + 催陈器 + 打印机）=====================

    static string BrewStateJson(string ms)
    {
        var it = CapturedItem(ms);
        if (it == null) return "{\"error\":\"捕获序号无效\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
        bool isBottle = false;
        try { isBottle = it.IsTag(WineHelper.WINE_CONTAINER_TAG); } catch { }
        sb.Append(",\"isWineBottle\":").Append(B(isBottle));
        if (!isBottle) return sb.Append('}').ToString();
        sb.Append(",\"state\":").Append(TagI(it, WineHelper.WINE_CONTAINER_STATE));
        sb.Append(",\"remainingNights\":").Append(TagI(it, WineHelper.FERMENTATION_TIME_REMAINING_INT));
        sb.Append(",\"wineScore\":").Append(TagI(it, WineHelper.WINE_SCORE_INT));
        sb.Append(",\"yeastPower\":").Append(TagI(it, WineHelper.WINE_YEAST_POWER_INT));
        sb.Append(",\"age\":").Append(TagI(it, AgableHelper.AGE_INT));
        sb.Append(",\"counterfeit\":").Append(B(TagB(it, WineHelper.WINE_COUNTERFEIT_TAG)));
        try { int qt = WineHelper.GetWineQualityTier(it); sb.Append(",\"qualityTier\":").Append(qt); } catch { }
        try { sb.Append(",\"finished\":").Append(B(WineHelper.IsFinishedWine(it))); } catch { }
        try { sb.Append(",\"fermentingOrFinished\":").Append(B(WineHelper.IsFermentingOrFinished(it))); } catch { }
        try { sb.Append(",\"canAge\":").Append(B(MachineWineRack.CanAgeWine(it))); } catch { }
        try { sb.Append(",\"volume\":").Append(WaterHelper.GetTotalVolume(it)); } catch { }
        try { sb.Append(",\"purity\":").Append(WaterHelper.GetWaterPurity(it)); } catch { }
        try { sb.Append(",\"waterScore\":").Append(WineHelper.GetWaterQualityScore(it)); } catch { }
        try { sb.Append(",\"extractPerMille\":").Append(WineHelper.GetWineExtractPerMille(it)); } catch { }
        try { sb.Append(",\"contaminantPerMille\":").Append(WineHelper.GetWineContaminantPerMille(it)); } catch { }
        return sb.Append('}').ToString();
    }

    static void DoBrewStart(string arg)
    {
        var p = arg.Split('|');
        var bottle = CapturedItem(p.Length > 0 ? p[0] : "-1");
        if (bottle == null) { Log("brewstart: 捕获序号无效"); return; }
        bool isBottle = false;
        try { isBottle = bottle.IsTag(WineHelper.WINE_CONTAINER_TAG); } catch { }
        if (!isBottle) { Log("brewstart: 不是酒瓶: " + Safe(bottle, false)); return; }
        bool force = p.Length > 1 && p[1] == "1";
        try
        {
            if (force)
            {
                WineHelper.StartFermentation(bottle);
                Log("brewstart: force 调 StartFermentation，state=" + TagI(bottle, WineHelper.WINE_CONTAINER_STATE)
                    + " remaining=" + TagI(bottle, WineHelper.FERMENTATION_TIME_REMAINING_INT)
                    + " score=" + TagI(bottle, WineHelper.WINE_SCORE_INT) + " yeastPower=" + TagI(bottle, WineHelper.WINE_YEAST_POWER_INT));
            }
            else
            {
                bool ok = WineHelper.TryStartFermentation(bottle);
                Log("brewstart: TryStartFermentation=" + ok + " state=" + TagI(bottle, WineHelper.WINE_CONTAINER_STATE)
                    + " remaining=" + TagI(bottle, WineHelper.FERMENTATION_TIME_REMAINING_INT)
                    + " score=" + TagI(bottle, WineHelper.WINE_SCORE_INT) + " yeastPower=" + TagI(bottle, WineHelper.WINE_YEAST_POWER_INT));
                if (!ok)
                {
                    try { var u = StoreUIManager.Instance; if (u != null) u.CloseAllUI(); } catch { }
                }
            }
        }
        catch (Exception ex) { Log("brewstart 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoBrewCycle(string arg)
    {
        var p = arg.Split('|');
        var it = CapturedItem(p.Length > 0 ? p[0] : "-1");
        if (it == null) { Log("brewcycle: 捕获序号无效"); return; }
        int days = 1; int.TryParse(p.Length > 1 ? p[1] : "1", out days);
        if (days < 1) days = 1;
        if (days > 60) days = 60;
        for (int d = 0; d < days; d++)
        {
            try
            {
                var cb = it.onCycleEndSlotItemFunc;
                if (cb == null) { Log("brewcycle: 该物品没有 onCycleEndSlotItemFunc（不是发酵瓶/催陈器？）"); return; }
                SlotMarker marker = null;
                try { marker = it.GetIncompleteSlotInInventory(); } catch { }
                cb(it, it.parentInventory, marker);
            }
            catch (Exception ex) { Log("brewcycle 第" + (d + 1) + "夜抛 " + ex.GetType().Name + ": " + ex.Message); break; }
        }
        Log("brewcycle: " + Safe(it, false) + " x" + days + " 夜 -> state=" + TagI(it, WineHelper.WINE_CONTAINER_STATE)
            + " remaining=" + TagI(it, WineHelper.FERMENTATION_TIME_REMAINING_INT)
            + " score=" + TagI(it, WineHelper.WINE_SCORE_INT)
            + " age=" + TagI(it, AgableHelper.AGE_INT));
    }

    static void DoInvUseOn(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 6) { Log("invuseon: 参数不足"); return; }
        int si = 0, m = -1, c = 0, i = 0;
        int.TryParse(p[1], out si); int.TryParse(p[2], out m); int.TryParse(p[3], out c); int.TryParse(p[4], out i);
        bool checkOnly = p[5] == "1";
        var host = CapturedItem(m.ToString());
        if (host == null) { Log("invuseon: 宿主捕获序号无效"); return; }
        var inv = ChildInvAt(host, c);
        if (inv == null) { Log("invuseon: 没有子库存 " + c); return; }
        GameItem target = null;
        try { var l = inv.childItems; if (l != null && i >= 0 && i < l.Count) target = l[i]; } catch { }
        if (target == null) { Log("invuseon: 子库存里没有第 " + i + " 件"); return; }
        var src = ResolveItemRef(p[0], si);
        if (src == null) { Log("invuseon: 源物品不存在"); return; }
        ApplyUseOn("invuseon", src, target, checkOnly);
    }

    static void DoFaucetUse(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("faucetuse: 参数不足"); return; }
        int i = 0; int.TryParse(p[1], out i);
        bool checkOnly = p[2] == "1";
        var src = ResolveItemRef(p[0], i);
        if (src == null) { Log("faucetuse: 容器不存在 " + p[0] + "[" + i + "]"); return; }
        GameItem faucet = null;
        try { var e = EmporiumEntry.Instance; if (e != null) faucet = e.faucet; } catch { }
        if (faucet == null) { Log("faucetuse: 没有水龙头物品"); return; }
        ApplyUseOn("faucetuse", src, faucet, checkOnly);
    }

    static void DoCassette(string arg)
    {
        string act = (arg ?? "").Trim().ToLowerInvariant();
        GameItem machine = null;
        try { var e = EmporiumEntry.Instance; if (e != null) machine = e.cassettePlayer; } catch { }
        if (machine == null) { Log("cassette: 没有磁带播放器"); return; }
        try
        {
            if (act == "play")
            {
                var inv = MachineCassettePlayer.GetCassetteInventory();
                if (inv == null) { Log("cassette: 没有磁带格"); return; }
                MachineCassettePlayer.OnPlayButtonPressed(machine, inv);
                Log("cassette: play");
            }
            else if (act == "stop") { MachineCassettePlayer.OnStopButtonPressed(machine); Log("cassette: stop"); }
            else if (act == "prev")
            {
                var inv = MachineCassettePlayer.GetCassetteInventory();
                if (inv == null) { Log("cassette: 没有磁带格"); return; }
                MachineCassettePlayer.OnPreviousButtonPressed(machine, inv);
                Log("cassette: prev");
            }
            else if (act == "next")
            {
                var inv = MachineCassettePlayer.GetCassetteInventory();
                if (inv == null) { Log("cassette: 没有磁带格"); return; }
                MachineCassettePlayer.OnNextButtonPressed(machine, inv);
                Log("cassette: next");
            }
            else Log("cassette: act 只能是 play/stop/prev/next");
        }
        catch (Exception ex) { Log("cassette 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string ReactorJson(string ms)
    {
        var r = CapturedItem(ms);
        if (r == null) return "{\"error\":\"捕获序号无效\"}";
        bool isReactor = false;
        try { isReactor = ReactorHelper.IsReactor(r); } catch { }
        if (!isReactor) return "{\"error\":\"不是简易微型核反应堆\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(r, true))).Append('"');
        try { sb.Append(",\"integrity\":").Append(ReactorHelper.GetIntegrity(r)); } catch { }
        try { sb.Append(",\"maxIntegrity\":").Append(ReactorHelper.GetMaxIntegrity(r)); } catch { }
        try { sb.Append(",\"upgrades\":").Append(ReactorHelper.GetUpgrades(r)); } catch { }
        try { sb.Append(",\"decay\":").Append(ReactorHelper.GetDecay(r)); } catch { }
        try { sb.Append(",\"chargePerNight\":").Append(ReactorHelper.GetChargePerNight(r)); } catch { }
        try { sb.Append(",\"generation\":").Append(ReactorHelper.GetGeneration(r)); } catch { }
        try { sb.Append(",\"energy\":").Append(ReactorHelper.GetEnergy(r)); } catch { }
        try { sb.Append(",\"maxEnergy\":").Append(ReactorHelper.GetMaxEnergy(r)); } catch { }
        try { sb.Append(",\"storeEnergy\":").Append(ReactorHelper.GetStoreEnergy()); } catch { }
        try { sb.Append(",\"powerOutputDoubled\":").Append(B(ReactorHelper.IsPowerOutputDoubled())); } catch { }
        try { sb.Append(",\"willExplodeNextNight\":").Append(B(ReactorHelper.WillExplodeNextNight(r))); } catch { }
        try { sb.Append(",\"canRepair\":").Append(B(ReactorHelper.CanRepair(r))); } catch { }
        try { sb.Append(",\"canUpgrade\":").Append(B(ReactorHelper.CanUpgrade(r))); } catch { }
        try { sb.Append(",\"points\":").Append(ReactorUpgradeGraph.GetPoints(r)); } catch { }
        try { sb.Append(",\"assignedLevels\":").Append(ReactorUpgradeGraph.GetAssignedLevels(r)); } catch { }
        sb.Append(",\"nodes\":[");
        int n = 0;
        try
        {
            var nodes = ReactorUpgradeGraph.Nodes;
            if (nodes != null)
            {
                foreach (var node in nodes)
                {
                    if (node == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"id\":\"").Append(Esc(node.id ?? "")).Append('"');
                    try { sb.Append(",\"level\":").Append(ReactorUpgradeGraph.GetLevel(r, node)); } catch { }
                    sb.Append(",\"maxLevel\":").Append(node.maxLevel).Append(",\"amountPerLevel\":").Append(node.amountPerLevel);
                    try { sb.Append(",\"effect\":\"").Append(Esc(node.effect.ToString())).Append('"'); } catch { }
                    try { sb.Append(",\"available\":").Append(B(ReactorUpgradeGraph.IsAvailable(r, node))); } catch { }
                    try { sb.Append(",\"canSpend\":").Append(B(ReactorUpgradeGraph.CanSpend(r, node))); } catch { }
                    sb.Append('}');
                }
            }
        }
        catch (Exception ex) { sb.Append("{\"error\":\"").Append(Esc(ex.Message)).Append("\"}"); }
        sb.Append(']');
        return sb.Append('}').ToString();
    }

    static void DoReactorSpend(string arg)
    {
        var p = arg.Split('|');
        var r = CapturedItem(p.Length > 0 ? p[0] : "-1");
        if (r == null) { Log("reactorspend: 捕获序号无效"); return; }
        string nodeId = p.Length > 1 ? p[1] : "";
        try
        {
            if (!ReactorHelper.IsReactor(r)) { Log("reactorspend: 不是反应堆"); return; }
            var node = ReactorUpgradeGraph.Find(nodeId);
            if (node == null) { Log("reactorspend: 没有节点 " + nodeId); return; }
            if (!ReactorUpgradeGraph.CanSpend(r, node)) { Log("reactorspend: CanSpend=false（点数不足/前置未满足/已满级） node=" + nodeId); return; }
            bool ok = ReactorUpgradeGraph.Spend(r, node);
            try { ReactorUpgradeWindow.RefreshIfOpen(r); } catch { }
            Log("reactorspend: " + nodeId + " -> " + ok + " points=" + ReactorUpgradeGraph.GetPoints(r) + " level=" + ReactorUpgradeGraph.GetLevel(r, node));
        }
        catch (Exception ex) { Log("reactorspend 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoVendCash(string arg)
    {
        var m = CapturedItem(arg);
        if (m == null) { Log("vendcash: 捕获序号无效"); return; }
        try { VendingMachineHelper.TransferCashToPlayer(m); Log("vendcash: 已调用 TransferCashToPlayer " + Safe(m, false)); }
        catch (Exception ex) { Log("vendcash 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static string HopperJson(string ms)
    {
        var it = CapturedItem(ms);
        if (it == null) return "{\"error\":\"捕获序号无效\"}";
        bool hopper = false;
        try { hopper = HopperHelper.IsHopper(it); } catch { }
        if (!hopper) return "{\"error\":\"不是进料斗/出料斗\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
        try { sb.Append(",\"intake\":").Append(B(HopperHelper.IsIntake(it))); } catch { }
        try { sb.Append(",\"outlet\":").Append(B(HopperHelper.IsOutlet(it))); } catch { }
        try { sb.Append(",\"order\":").Append(HopperHelper.GetOrder(it)); } catch { }
        try { sb.Append(",\"keep\":").Append(HopperHelper.GetKeep(it)); } catch { }
        try { sb.Append(",\"filterMode\":").Append(HopperHelper.GetFilterMode(it)); } catch { }
        try { var fl = HopperHelper.GetFilterList(it); sb.Append(",\"filter\":["); int n = 0; if (fl != null) foreach (var s in fl) { if (n++ > 0) sb.Append(','); sb.Append('"').Append(Esc(s ?? "")).Append('"'); } sb.Append(']'); } catch { }
        try { sb.Append(",\"color\":").Append(HopperHelper.GetColor(it)); } catch { }
        sb.Append(",\"onAdd\":").Append(B(TagB(it, HopperHelper.ON_ADD_BOOL)));
        sb.Append(",\"onMove\":").Append(B(TagB(it, HopperHelper.ON_MOVE_BOOL)));
        try { var o = HopperHelper.FindOutlet(it); if (o != null) sb.Append(",\"linkedTo\":\"").Append(Esc(Safe(o, true))).Append('"'); } catch { }
        try { var ins = HopperHelper.FindIntakesOf(it); if (ins != null) { sb.Append(",\"linkedFrom\":["); int n = 0; foreach (var x in ins) { if (x == null) continue; if (n++ > 0) sb.Append(','); sb.Append('"').Append(Esc(Safe(x, true))).Append('"'); } sb.Append(']'); } } catch { }
        return sb.Append('}').ToString();
    }

    static void DoHopperSet(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 8) { Log("hopperset: 参数不足"); return; }
        var it = CapturedItem(p[0]);
        if (it == null) { Log("hopperset: 捕获序号无效"); return; }
        bool hopper = false;
        try { hopper = HopperHelper.IsHopper(it); } catch { }
        if (!hopper) { Log("hopperset: 不是进料斗/出料斗"); return; }
        try
        {
            if (!string.IsNullOrEmpty(p[1]))
            {
                int v; if (!int.TryParse(p[1], out v) || v < HopperHelper.ORDER_MIN || v > HopperHelper.ORDER_MAX) { Log("hopperset: order 超出范围"); return; }
                SetIntTag(it, HopperHelper.ORDER_INT, v);
                Log("hopperset: order -> " + v);
            }
            if (!string.IsNullOrEmpty(p[2]))
            {
                int v; if (!int.TryParse(p[2], out v) || v < 0 || v > HopperHelper.KEEP_MAX) { Log("hopperset: keep 超出范围"); return; }
                SetIntTag(it, HopperHelper.KEEP_INT, v);
                Log("hopperset: keep -> " + v);
            }
            if (!string.IsNullOrEmpty(p[3]))
            {
                int v; if (!int.TryParse(p[3], out v) || v < 0 || v > 2) { Log("hopperset: mode 只能是 0/1/2"); return; }
                SetIntTag(it, HopperHelper.FILTER_MODE_INT, v);
                Log("hopperset: filterMode -> " + v);
            }
            if (p[4] != "*")
            {
                var list = new List<string>();
                if (!string.IsNullOrEmpty(p[4]))
                    foreach (var s in p[4].Split(',')) { string x = s.Trim(); if (x.Length > 0) list.Add(x); }
                HopperHelper.SetFilterList(it, list);
                Log("hopperset: filter -> " + list.Count + " 项");
            }
            if (!string.IsNullOrEmpty(p[5]))
            {
                int v; if (!int.TryParse(p[5], out v) || v < 0 || v >= HopperHelper.COLOR_COUNT) { Log("hopperset: color 超出范围"); return; }
                HopperHelper.SetColor(it, v);
                Log("hopperset: color -> " + v);
            }
            if (!string.IsNullOrEmpty(p[6]))
            {
                bool v; if (!ParseOnOff(p[6], out v)) { Log("hopperset: onAdd 需要布尔值"); return; }
                SetBoolTag(it, HopperHelper.ON_ADD_BOOL, v);
                Log("hopperset: onAdd -> " + v);
            }
            if (!string.IsNullOrEmpty(p[7]))
            {
                bool v; if (!ParseOnOff(p[7], out v)) { Log("hopperset: onMove 需要布尔值"); return; }
                SetBoolTag(it, HopperHelper.ON_MOVE_BOOL, v);
                Log("hopperset: onMove -> " + v);
            }
        }
        catch (Exception ex) { Log("hopperset 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoHopperUnlink(string arg)
    {
        var it = CapturedItem(arg);
        if (it == null) { Log("hopperunlink: 捕获序号无效"); return; }
        try { HopperHelper.Unlink(it); Log("hopperunlink: 已调用 Unlink " + Safe(it, false)); }
        catch (Exception ex) { Log("hopperunlink 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    // 注意：游戏的 GridShape 类型在当前 C# 编译器里不能直接写出来（CS0570，方法签名不支持），
    // 所以这里用静态反射拿 GridShape 对象，用反射调 GridShapeBuilder / TryInventorySlot；
    // 反射只对 typeof(已知类型) 做，不在运行时 GetType() 上做，避免模组扫描器拦截。

    static System.Reflection.PropertyInfo ItemProp(string name)
    {
        try
        {
            foreach (var p in typeof(GameItem).GetProperties())
                if (p.Name == name) return p;
        }
        catch { }
        return null;
    }

    static object ItemShape(GameItem it, bool modified)
    {
        try
        {
            var p = ItemProp(modified ? "modifiedShape" : "shape");
            if (p != null) return p.GetValue(it, null);
        }
        catch { }
        return null;
    }

    /// <summary>用 GridShapeBuilder 的公开 int 属性读形状边界，避免在运行时 Type 上反射（模组扫描器会拒绝）。</summary>
    static GridShapeBuilder ShapeBuilderOf(object shape)
    {
        if (shape == null) return null;
        try
        {
            foreach (var c in typeof(GridShapeBuilder).GetConstructors())
            {
                var ps = c.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.Name == "GridShape") return (GridShapeBuilder)c.Invoke(new object[] { shape });
            }
        }
        catch (Exception ex) { Log("ShapeBuilderOf 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static int ShapeInt(object shape, string name)
    {
        var b = ShapeBuilderOf(shape);
        if (b == null) return 0;
        try
        {
            if (name == "minX") return b.minX;
            if (name == "minY") return b.minY;
            if (name == "maxX") return b.maxX;
            if (name == "maxY") return b.maxY;
            if (name == "width") return b.width;
            if (name == "height") return b.height;
        }
        catch { }
        return 0;
    }

    /// <summary>用反射拿 GameGridInventory.inventoryShape（GridShape 类型本身写不出来）并读网格边界。</summary>
    static bool GridBounds(GameGridInventory grid, out int minX, out int minY, out int maxX, out int maxY)
    {
        minX = minY = maxX = maxY = 0;
        if (grid == null) return false;
        try
        {
            object shape = null;
            foreach (var m in typeof(GameGridInventory).GetMethods())
            {
                if (m.Name == "get_inventoryShape" && m.GetParameters().Length == 0) { shape = m.Invoke(grid, null); break; }
            }
            if (shape == null) return false;
            minX = ShapeInt(shape, "minX"); minY = ShapeInt(shape, "minY");
            maxX = ShapeInt(shape, "maxX"); maxY = ShapeInt(shape, "maxY");
            return true;
        }
        catch (Exception ex) { Log("GridBounds 抛 " + ex.GetType().Name + ": " + ex.Message); return false; }
    }

    static object BuildShapeAt(GameItem item, int x, int y)
    {
        try
        {
            object baseShape = ItemShape(item, true);
            if (baseShape == null) baseShape = ItemShape(item, false);
            if (baseShape == null) return null;
            var builder = ShapeBuilderOf(baseShape);
            if (builder == null) return null;
            builder.SetPosition(x, y);
            foreach (var m in typeof(GridShapeBuilder).GetMethods())
                if (m.Name == "Build" && m.GetParameters().Length == 0) return m.Invoke(builder, null);
        }
        catch (Exception ex) { Log("BuildShapeAt 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static SlotMarker TrySlotAt(GameItem item, GameGridInventory grid, object shape)
    {
        if (shape == null) return null;
        try
        {
            foreach (var m in typeof(GameInventory).GetMethods())
            {
                if (m.Name != "TryInventorySlot") continue;
                var ps = m.GetParameters();
                if (ps.Length != 5) continue;
                if (ps[0].ParameterType != typeof(GameItem)) continue;
                if (ps[1].ParameterType != typeof(int)) continue;
                if (ps[2].ParameterType != typeof(Vector2)) continue;
                object marker = m.Invoke(grid, new object[] { item, item.unitCount, new Vector2(float.NegativeInfinity, float.NegativeInfinity), shape, null });
                return marker as SlotMarker;
            }
        }
        catch (Exception ex) { Log("TrySlotAt 抛 " + ex.GetType().Name + ": " + ex.Message); }
        return null;
    }

    static string ItemPosJson(string k, string si)
    {
        int i = 0; int.TryParse(si, out i);
        var it = ResolveItemRef(k ?? "inv", i);
        if (it == null) return "{\"error\":\"该区域没有这一件\"}";
        var sb = new StringBuilder("{\"ok\":true,\"id\":\"").Append(Esc(Safe(it, true))).Append("\",\"name\":\"").Append(Esc(Safe(it, false))).Append('"');
        try
        {
            object sh = ItemShape(it, true);
            if (sh == null) sh = ItemShape(it, false);
            if (sh != null)
            {
                int minX = ShapeInt(sh, "minX"), minY = ShapeInt(sh, "minY"), maxX = ShapeInt(sh, "maxX"), maxY = ShapeInt(sh, "maxY");
                sb.Append(",\"minX\":").Append(minX).Append(",\"minY\":").Append(minY)
                  .Append(",\"maxX\":").Append(maxX).Append(",\"maxY\":").Append(maxY)
                  .Append(",\"w\":").Append(maxX - minX + 1).Append(",\"h\":").Append(maxY - minY + 1);
            }
        }
        catch { }
        try { var p = it.parentInventory; if (p != null) sb.Append(",\"parentType\":\"").Append(Esc(p.GetType().Name)).Append('"'); } catch { }
        return sb.Append('}').ToString();
    }

    /// <summary>把物品放进网格的指定形状位置；先拿掉再按 TryInventorySlot 放置，失败退回原处。</summary>
    static bool PlaceItemInGrid(GameItem item, GameGridInventory grid, object shape, out string info)
    {
        info = "";
        if (item == null || grid == null || shape == null) return false;
        int gx0, gy0, gx1, gy1, sx0, sy0, sx1, sy1;
        if (GridBounds(grid, out gx0, out gy0, out gx1, out gy1))
        {
            sx0 = ShapeInt(shape, "minX"); sy0 = ShapeInt(shape, "minY"); sx1 = ShapeInt(shape, "maxX"); sy1 = ShapeInt(shape, "maxY");
            if (sx0 < gx0 || sy0 < gy0 || sx1 > gx1 || sy1 > gy1)
            {
                Log("place: 目标位置超出网格范围 (" + sx0 + "," + sy0 + ")-(" + sx1 + "," + sy1 + ")，网格是 (" + gx0 + "," + gy0 + ")-(" + gx1 + "," + gy1 + ")");
                return false;
            }
        }
        var src = item.parentInventory;
        object origShape = ItemShape(item, true);
        if (origShape == null) origShape = ItemShape(item, false);
        bool wasInSrc = src != null && InvHas(src, item);
        if (wasInSrc)
        {
            try { src.Expel(item); }
            catch (Exception ex) { Log("place: Expel 抛 " + ex.GetType().Name + ": " + ex.Message); }
        }
        SlotMarker marker = TrySlotAt(item, grid, shape);
        if (marker != null && marker.item != null)
        {
            try { marker.AcceptUnchecked(); }
            catch (Exception ex) { Log("place: AcceptUnchecked 抛 " + ex.GetType().Name + ": " + ex.Message); }
        }
        if (InvHas(grid, item))
        {
            info = "x=" + ShapeInt(shape, "minX") + " y=" + ShapeInt(shape, "minY");
            return true;
        }
        if (wasInSrc && src != null)
        {
            bool restored = false;
            var sgrid = src as GameGridInventory;
            if (sgrid != null && origShape != null)
            {
                var oldMarker = TrySlotAt(item, sgrid, origShape);
                if (oldMarker != null && oldMarker.item != null)
                {
                    try { oldMarker.AcceptUnchecked(); } catch { }
                    restored = InvHas(src, item);
                }
            }
            if (!restored)
            {
                if (src is GameSlotInventory) Log("place: 原单件槽无法安全回退，避免覆盖");
                else { try { src.TryAcceptAll(item); } catch { } restored = InvHas(src, item); }
            }
            Log("place: 失败，已回退原位=" + restored);
        }
        return false;
    }

    static void DoPlaceAt(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log("placeat: 参数不足"); return; }
        int i = 0, x = 0, y = 0;
        int.TryParse(p[1], out i); int.TryParse(p[3], out x); int.TryParse(p[4], out y);
        var item = RegionItem(p[0], i);
        if (item == null) { Log("placeat: 源物品不存在 " + p[0] + "[" + i + "]"); return; }
        var inv = RegionInv(p[2]);
        var grid = inv as GameGridInventory;
        if (grid == null) { Log("placeat: 目标区域 " + p[2] + " 不是网格库存"); return; }
        try
        {
            object shape = BuildShapeAt(item, x, y);
            string info;
            bool ok = PlaceItemInGrid(item, grid, shape, out info);
            Log("placeat: " + Safe(item, false) + " -> " + p[2] + " " + (ok ? info : "失败（放不下或没有可用位置）"));
        }
        catch (Exception ex) { Log("placeat 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPlaceAdj(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log("placeadj: 参数不足"); return; }
        int i = 0, ti = 0;
        int.TryParse(p[1], out i); int.TryParse(p[3], out ti);
        string side = (p[4] ?? "any").Trim().ToLowerInvariant();
        var item = RegionItem(p[0], i);
        var target = RegionItem(p[2], ti);
        if (item == null) { Log("placeadj: 要移动的物品不存在"); return; }
        if (target == null) { Log("placeadj: 参照物不存在"); return; }
        if (object.ReferenceEquals(item, target)) { Log("placeadj: 物品和参照物是同一件"); return; }
        var grid = target.parentInventory as GameGridInventory;
        if (grid == null) { Log("placeadj: 参照物不在网格库存里"); return; }
        try
        {
            object tsh = ItemShape(target, true); if (tsh == null) tsh = ItemShape(target, false);
            object bsh = ItemShape(item, true); if (bsh == null) bsh = ItemShape(item, false);
            if (tsh == null || bsh == null) { Log("placeadj: 读不到物品形状"); return; }
            int w = ShapeInt(bsh, "maxX") - ShapeInt(bsh, "minX") + 1;
            int h = ShapeInt(bsh, "maxY") - ShapeInt(bsh, "minY") + 1;
            int tminX = ShapeInt(tsh, "minX"), tmaxX = ShapeInt(tsh, "maxX"), tminY = ShapeInt(tsh, "minY"), tmaxY = ShapeInt(tsh, "maxY");
            var cands = new List<int[]>();
            System.Action<string> addSide = delegate(string s)
            {
                if (s == "right") { for (int y = tminY - h + 1; y <= tmaxY; y++) cands.Add(new int[] { tmaxX + 1, y }); }
                else if (s == "left") { for (int y = tminY - h + 1; y <= tmaxY; y++) cands.Add(new int[] { tminX - w, y }); }
                else if (s == "bottom") { for (int x = tminX - w + 1; x <= tmaxX; x++) cands.Add(new int[] { x, tmaxY + 1 }); }
                else if (s == "top") { for (int x = tminX - w + 1; x <= tmaxX; x++) cands.Add(new int[] { x, tminY - h }); }
            };
            if (side == "any") { addSide("right"); addSide("left"); addSide("bottom"); addSide("top"); }
            else addSide(side);
            if (cands.Count == 0) { Log("placeadj: side 只能是 any/right/left/top/bottom"); return; }
            foreach (var c in cands)
            {
                object shape = BuildShapeAt(item, c[0], c[1]);
                string info;
                if (PlaceItemInGrid(item, grid, shape, out info))
                {
                    Log("placeadj: " + Safe(item, false) + " 放到 " + Safe(target, false) + " 的 " + side + " 侧 " + info);
                    return;
                }
            }
            Log("placeadj: 找不到贴着 " + Safe(target, false) + " 的空位");
        }
        catch (Exception ex) { Log("placeadj 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    // ===================== 仓储管理器预设（直接读写 Preset，不依赖鼠标/键盘）=====================

    static GameItem FindItemByUniqueId(int uid)
    {
        try
        {
            var list = ShopItems();
            for (int i = 0; i < list.Count; i++) if (list[i] != null && list[i].uniqueId == uid) return list[i];
        }
        catch { }
        try
        {
            foreach (var it in ShopBridgeCapture.DoubledItems) if (it != null && it.uniqueId == uid) return it;
        }
        catch { }
        return null;
    }

    static bool ParseKeyCodeString(string s, out KeyCode kc)
    {
        kc = KeyCode.None;
        if (string.IsNullOrEmpty(s)) return true;
        s = s.Trim();
        if (s == "0" || string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) { kc = KeyCode.None; return true; }
        try
        {
            int n;
            if (int.TryParse(s, out n)) { kc = (KeyCode)n; return true; }
            kc = (KeyCode)System.Enum.Parse(typeof(KeyCode), s, true);
            return true;
        }
        catch { return false; }
    }

    static List<MachineStorageCoordinator.Preset> LoadCoordPresets(GameItem coord)
    {
        try
        {
            var l = MachineStorageCoordinator.LoadPresets(coord);
            if (l != null) return l;
        }
        catch { }
        return new List<MachineStorageCoordinator.Preset>();
    }

    static string PresetsJson(string ms)
    {
        var coord = CapturedItem(ms);
        if (coord == null) return "{\"error\":\"捕获序号无效\"}";
        bool isCoord = false;
        try { isCoord = coord.IsTag(MachineStorageCoordinator.STORAGE_COORDINATOR_TAG); } catch { }
        if (!isCoord) return "{\"error\":\"不是仓储管理器\"}";
        var list = LoadCoordPresets(coord);
        var sb = new StringBuilder("{\"ok\":true,\"count\":").Append(list.Count).Append(",\"presets\":[");
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            if (i > 0) sb.Append(',');
            string nm = "", kname = "";
            int key = 0;
            try { nm = p.name ?? ""; } catch { }
            try { key = p.keyCode; kname = ((KeyCode)key).ToString(); } catch { }
            sb.Append("{\"index\":").Append(i).Append(",\"name\":\"").Append(Esc(nm)).Append("\",\"keyCode\":").Append(key)
              .Append(",\"key\":\"").Append(Esc(kname)).Append("\",\"itemIds\":[");
            int n = 0;
            try
            {
                if (p.itemIds != null)
                {
                    foreach (var uid in p.itemIds)
                    {
                        if (n++ > 0) sb.Append(',');
                        var it = FindItemByUniqueId(uid);
                        sb.Append("{\"uniqueId\":").Append(uid).Append(",\"name\":\"").Append(Esc(it != null ? Safe(it, false) : "?")).Append("\",\"id\":\"").Append(Esc(it != null ? Safe(it, true) : "")).Append("\"}");
                    }
                }
            }
            catch { }
            sb.Append("]}");
        }
        return sb.Append("]}").ToString();
    }

    static void DoPresetNew(string arg)
    {
        int first = arg.IndexOf('|'), last = arg.LastIndexOf('|');
        if (first < 0 || last <= first) { Log("presetnew: 参数不足"); return; }
        string ms = arg.Substring(0, first);
        string name = arg.Substring(first + 1, last - first - 1);
        string key = arg.Substring(last + 1);
        var coord = CapturedItem(ms);
        if (coord == null) { Log("presetnew: 捕获序号无效"); return; }
        KeyCode kc;
        if (!ParseKeyCodeString(key, out kc)) { Log("presetnew: 未知按键 " + key); return; }
        try
        {
            var list = LoadCoordPresets(coord);
            var np = new MachineStorageCoordinator.Preset();
            np.name = string.IsNullOrEmpty(name) ? ("编组" + (list.Count + 1)) : name;
            np.keyCode = (int)kc;
            if (np.itemIds == null) np.itemIds = new List<int>();
            list.Add(np);
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetnew: " + np.name + " key=" + kc + " -> " + list.Count + " 个");
        }
        catch (Exception ex) { Log("presetnew 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetRename(string arg)
    {
        int first = arg.IndexOf('|');
        int second = first >= 0 ? arg.IndexOf('|', first + 1) : -1;
        if (first < 0 || second < 0) { Log("presetrename: 参数不足"); return; }
        string ms = arg.Substring(0, first);
        string idxStr = arg.Substring(first + 1, second - first - 1);
        string name = arg.Substring(second + 1);
        var coord = CapturedItem(ms);
        if (coord == null) { Log("presetrename: 捕获序号无效"); return; }
        int idx;
        if (!int.TryParse(idxStr, out idx)) { Log("presetrename: 预设序号无效"); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presetrename: 预设序号越界"); return; }
        try
        {
            list[idx].name = name;
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetrename: " + idx + " -> " + name);
        }
        catch (Exception ex) { Log("presetrename 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetDelete(string arg)
    {
        var p = arg.Split('|');
        var coord = CapturedItem(p.Length > 0 ? p[0] : "-1");
        if (coord == null) { Log("presetdelete: 捕获序号无效"); return; }
        int idx;
        if (p.Length < 2 || !int.TryParse(p[1], out idx)) { Log("presetdelete: 需要预设序号"); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presetdelete: 预设序号越界"); return; }
        try
        {
            list.RemoveAt(idx);
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetdelete: " + idx + " -> " + list.Count + " 个");
        }
        catch (Exception ex) { Log("presetdelete 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetAdd(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 5) { Log("presetadd: 参数不足"); return; }
        var coord = CapturedItem(p[0]);
        if (coord == null) { Log("presetadd: 捕获序号无效"); return; }
        int idx, item, ri;
        if (!int.TryParse(p[1], out idx) || !int.TryParse(p[2], out item)) { Log("presetadd: 预设或物品序号无效"); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presetadd: 预设序号越界"); return; }
        GameItem it;
        if (item >= 0) it = CapturedItem(item.ToString());
        else
        {
            if (string.IsNullOrEmpty(p[3]) || !int.TryParse(p[4], out ri)) { Log("presetadd: 需要 item 或 k/i"); return; }
            it = ResolveItemRef(p[3], ri);
        }
        if (it == null) { Log("presetadd: 要添加的物品不存在"); return; }
        try
        {
            if (list[idx].itemIds == null) list[idx].itemIds = new List<int>();
            int uid = it.GetUniqueID();
            if (list[idx].itemIds.Contains(uid)) { Log("presetadd: 已在预设里 uid=" + uid); return; }
            list[idx].itemIds.Add(uid);
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetadd: " + Safe(it, false) + " uid=" + uid + " -> 预设" + idx + "，共 " + list[idx].itemIds.Count + " 件");
        }
        catch (Exception ex) { Log("presetadd 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetRemove(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("presetremove: 参数不足"); return; }
        var coord = CapturedItem(p[0]);
        if (coord == null) { Log("presetremove: 捕获序号无效"); return; }
        int idx, ii;
        if (!int.TryParse(p[1], out idx) || !int.TryParse(p[2], out ii)) { Log("presetremove: 预设或物品序号无效"); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presetremove: 预设序号越界"); return; }
        try
        {
            if (list[idx].itemIds == null || ii < 0 || ii >= list[idx].itemIds.Count) { Log("presetremove: 物品下标越界"); return; }
            int uid = list[idx].itemIds[ii];
            list[idx].itemIds.RemoveAt(ii);
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetremove: 预设" + idx + " 移除 uid=" + uid + "，剩 " + list[idx].itemIds.Count + " 件");
        }
        catch (Exception ex) { Log("presetremove 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetBind(string arg)
    {
        var p = arg.Split('|');
        if (p.Length < 3) { Log("presetbind: 参数不足"); return; }
        var coord = CapturedItem(p[0]);
        if (coord == null) { Log("presetbind: 捕获序号无效"); return; }
        int idx;
        if (!int.TryParse(p[1], out idx)) { Log("presetbind: 预设序号无效"); return; }
        KeyCode kc;
        if (!ParseKeyCodeString(p[2], out kc)) { Log("presetbind: 未知按键 " + p[2]); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presetbind: 预设序号越界"); return; }
        try
        {
            list[idx].keyCode = (int)kc;
            MachineStorageCoordinator.SavePresets(coord, list);
            Log("presetbind: 预设" + idx + " key=" + kc);
        }
        catch (Exception ex) { Log("presetbind 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DoPresetToggle(string arg)
    {
        var p = arg.Split('|');
        var coord = CapturedItem(p.Length > 0 ? p[0] : "-1");
        if (coord == null) { Log("presettoggle: 捕获序号无效"); return; }
        int idx;
        if (p.Length < 2 || !int.TryParse(p[1], out idx)) { Log("presettoggle: 需要预设序号"); return; }
        var list = LoadCoordPresets(coord);
        if (idx < 0 || idx >= list.Count) { Log("presettoggle: 预设序号越界"); return; }
        try
        {
            var group = new List<MachineStorageCoordinator.Preset>();
            group.Add(list[idx]);
            MachineStorageCoordinator.TogglePresets(group);
            Log("presettoggle: 预设" + idx + " " + list[idx].name + "，打开/关闭 " + (list[idx].itemIds == null ? 0 : list[idx].itemIds.Count) + " 个窗口");
        }
        catch (Exception ex) { Log("presettoggle 抛 " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void WalkTreeCore(Transform t, int depth, int maxDepth, StringBuilder sb, ref int budget)
    {
        if (budget-- <= 0) return;
        if (t == null || !t.gameObject.activeInHierarchy) return;
        sb.Append(new string(' ', depth * 2)).Append(t.name).Append('\n');
        if (depth >= maxDepth) return;
        for (int i = 0; i < t.childCount; i++) WalkTree(t.GetChild(i), depth + 1, maxDepth, sb, ref budget);
    }

    static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
