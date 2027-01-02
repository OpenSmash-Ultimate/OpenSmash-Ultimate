using System.Drawing;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    Setting[] _settings=[];
    SettingTab[] _settingsTabs=[];
    readonly Dictionary<string,string> _iniValues=new();
    readonly HashSet<string> _changedSettings=[];
    readonly Dictionary<string,Rectangle> _editRects=new();
    readonly TextBox _settingEdit=new() { IsVisible=false,Background=Avalonia.Media.Brush.Parse("#121214"),
        Foreground=Avalonia.Media.Brush.Parse("#F4F4F2"),BorderThickness=new Thickness(0),CornerRadius=new CornerRadius(0),MaxLength=64,Padding=new Thickness(4,2),
        // (the theme's 32 px floor made the box taller than its field below 1280 × 720: FitSettingEdit sizes it)
        MinHeight=0,VerticalContentAlignment=Avalonia.Layout.VerticalAlignment.Center };
    Rect _settingRect;
    int _settingsTab,_ddFirst=-1,_dropdownHoverIndex=-1;
    string? _openDropdownKey,_editingKey;
    bool _settingsLoaded;
    float _settingsRowH,_settingsViewTop,_settingsViewH,_settingsMaxScroll,_settingsScroll,_settingsTrackTop,_settingsTrackH,_settingsThumbH;
    float[] _rowTop=[],_rowHeadH=[];   // (_rowHeadH: the height of the section heading over a row, 0: none)
    readonly Dictionary<string,(float X,float W)> _levelTracks=new();   // (this frame's rows with a level: where each one's track is)
    double _ddAt;
    List<ModLine> _modLines=[];
    readonly HashSet<string> _knownGroups=[],_openGroups=[];
    readonly List<(string Name,string Version,bool Fetched,string Status,string Source)> _stdPlugins=[];
    int _setupProgress;
    string _setupStep="",_setupLog="",_setupSaid="";
    bool _setupModding;
    bool _modsChecked;
    int _modScroll,_modMaxScroll;
    float _modTrackTop,_modTrackH,_modThumbH;
    int ModActionCount=>ModActionIds.Length;
    // (2026-12-20) the list's search text and which mods it shows: all, the ones on, the ones off, the ones with a warning chip
    string _modFind="",_modShow="all";
    bool _modFindOn;   // (the search box was clicked: it shows its caret before a letter is typed)
    int[] _modCounts=new int[4];
    static readonly string[] ModShowKeys=["all","on","off","warn"],ModShowNames=["All","On","Off","Warnings"];
    void ModsRefilter(bool firstRow){BuildModLines();_modScroll=0;if(firstRow||_sel>=ModActionCount){(_modBar,_modPart)=(_modLines.Count>0||_modFind==""?"":ModSearchBar,"");_sel=_modLines.Count>0?ModActionCount:0;}InvalidateVisual();}
    bool ModsSearchOff(){if(_openDropdownKey?.StartsWith("modpick:")==true){_openDropdownKey=null;InvalidateVisual();return true;}if(_modFind.Length==0&&!_modFindOn)return false;_modFind="";_modFindOn=false;ModsRefilter(false);return true;}
    void ModsFilterOff(){if(_modFind.Length==0&&!_modFindOn&&_modShow=="all")return;_modFind="";_modFindOn=false;_modShow="all";BuildModLines();}   // (they do not outlive the page)
    // (typing on the Mods page searches its list: no box to click first. Not under a prompt or an open list)
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if(_board!=null){BoardType(e.Text??"");e.Handled=true;InvalidateVisual();return;}   // (PadBoard.cs)
        if(CodeOpen&&!HasPrompt&&!string.IsNullOrEmpty(e.Text)){string had=_roomTyped;RoomType(e.Text);if(_roomTyped!=had&&!_roomWrong)Sound(MenuSound.Type);e.Handled=true;return;}   // (PlayRoom.cs)
        if(PresetPicking&&_modal==null&&e.Text is{Length:>0}&&!char.IsControl(e.Text[0])){PickSearch(_pickFind+e.Text);e.Handled=true;return;}   // (PresetPicker.cs)
        if(IsInstaller||_view!="mods"||HasPrompt||_openDropdownKey!=null||string.IsNullOrEmpty(e.Text))return;
        foreach(char c in e.Text)if(!char.IsControl(c)&&_modFind.Length<40&&!(c==' '&&_modFind.Length==0))_modFind+=c;
        ModsRefilter(true);e.Handled=true;
    }
    static readonly string[] ModActionIds=["act:add","act:check"];   // (the buttons over the list, in the order the keys walk them)
    float ModListTop=>(PresetNote()==""?268:296)*_s;   // (PresetsArtwork.cs: a line over the list while a preset is on)
    float ModListView=>Math.Max(2,MathF.Floor((ClientSize.Height-(StatusH+12)*_s-ModListTop)/_s/38))*38;   // (whole rows)
    System.Drawing.Size ClientSize=>new((int)Math.Round(Bounds.Width*_pixelScale),(int)Math.Round(Bounds.Height*_pixelScale));
    string _storageText="",_updateState="",_updateMessage="",_updateDetail="",_updateLocal="",_updateHead="";
    bool _storageBusy,_updateApplying,_updateChecking;
    int _updateBehind;

    void InitializeDetails()
    {
        AttachedToVisualTree+=(_,_)=>StartMenuPads();DetachedFromVisualTree+=(_,_)=>StopMenuPads();   // (PadMenu.cs)
        InitializeSettings();LogicalChildren.Add(_settingEdit);VisualChildren.Add(_settingEdit);
        AttachedToVisualTree+=(_,_)=>ApplyWindowIcon();
        AttachedToVisualTree+=(_,_)=>UiLocale.Changed+=OnUiLanguageChanged;DetachedFromVisualTree+=(_,_)=>UiLocale.Changed-=OnUiLanguageChanged;
        _settingEdit.LostFocus+=(_,_)=>CommitEdit();
        _settingEdit.KeyDown+=(_,e)=> { if(e.Key is Key.Enter or Key.Escape){if(e.Key==Key.Escape)LeaveEdit();else CommitEdit();Focus();e.Handled=true;} };
    }
    void PaintDetails(Graphics g,int W,int H)
    {
        PageSeen();   // (ModsArtwork.cs)
        if(_view=="play")PaintPlayPage(g,W,H);else if(_view==ModsHome)PaintModsHome(g,W,H);else if(_view=="settings")PaintSettings(g,W,H);else if(_view=="profile")PaintProfile(g,W,H);else if(_view=="replay")PaintReplay(g,W,H);else if(_view=="news")PaintNews(g,W,H);else if(_view=="rooms")PaintRooms(g,W,H);else if(_view=="setup_modding")PaintSetupModding(g,W,H);else if(_view=="mods_browser")PaintMarketplace(g,W,H);else if(_view=="presets")PaintPresets(g,W,H);else if(_view==DownloadsPage)PaintDownloads(g,W,H);else if(_view==ProgressPage)PaintProgress(g,W,H);else PaintMods(g,W,H);
        if(_view=="mods"&&ModsHeld&&_modBar==""&&_sel>=ModActionCount&&_modPart!="remove"&&_modPart!="folder")_help=PresetNote();   // (PresetsArtwork.cs: why nothing can be switched now)
    }
    Rectangle _editFitted;
    void FitSettingEdit(Rectangle rect)
    {
        _editFitted=rect;
        _settingEdit.FontSize=17*_s/_pixelScale;_settingEdit.Width=Math.Max(1,(rect.Width-24*_s)/_pixelScale);_settingEdit.Height=Math.Max(1,(rect.Height-8*_s)/_pixelScale);
        var r=new Rect((rect.X+12*_s)/_pixelScale,(rect.Y+4*_s)/_pixelScale,_settingEdit.Width,_settingEdit.Height);if(r!=_settingRect){_settingRect=r;InvalidateArrange();}
    }
    // A new language: fonts (CJK faces) and text outlines are rebuilt, and the mod browser gets the same catalog.
    void OnUiLanguageChanged()
    {
        _fontCache.Clear();foreach(var path in _pathCache.Values)path.Dispose();_pathCache.Clear();BuildModLines();InvalidateVisual();   // (the mods' rows hold words too)
        _ = MarketplaceScript(UiLocale.WebScript+"window.__opensmashSetLocale && window.__opensmashSetLocale(window.__opensmashLocale);");
    }
    // (a file that another program holds: the page opens with what was read last, and says so)
    void LoadSettings()
    {
        // (Online mode's Private lobby or Your own server, still without its code or address, is no longer forgotten with the page)
        var pending=_settingsLoaded?_changedSettings.Where(k=>k is "lobby" or "code" or "server").ToDictionary(k=>k,k=>_iniValues.GetValueOrDefault(k,"")):[];
        var read=Project==null?null:ReadSettingsOrKeep();if(read==null)KeepPending(pending);
        if(read is {} fault)
            Avalonia.Threading.Dispatcher.UIThread.Post(()=>{if(!HasPrompt)Alert("Could not read the settings",fault.Message);});   // (after the page has opened: Navigate closes what is open)
    }
    // (reading begins by forgetting what was read before: what a file refuses to give is put back)
    Exception? ReadSettingsOrKeep()
    {
        var was=_iniValues.ToArray();var changed=_changedSettings.ToArray();
        try{ReadSettings();return null;}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        {
            foreach(var (key,value) in was)_iniValues[key]=value;
            _changedSettings.UnionWith(changed);return error;
        }
    }
    public string GetSetting(string key)=>_iniValues.GetValueOrDefault(key,"");
    // (OpenSmash.Core.OnlineSettings: a code, a host:port; and OnlineInput: one the game can use)
    static string MissingOnline(string lobby,string code,string host)=>OpenSmash.Core.OnlineSettings.Missing(lobby,code,lobby=="custom"?OpenSmash.Core.OnlineInput.Server(host)??"":host);
    // What Play has to know first: OK leads to its row, and back from there to the menu of Play it was asked in.
    void OnlineRow(string key)
    {
        void Open()
        {
            Navigate("settings");OpenSettingsPage(Array.FindIndex(_settingsTabs,t=>t.Name=="Online"));
            if(Array.FindIndex(GetVisibleSettings(),r=>r.Key==key) is >=0 and var row){_sel=row;_sideColumn=false;_rowReveal=true;}
        }
        if(_view=="play"&&_playOpen!=""&&PlayChoices.ElementAtOrDefault(_sel) is {} choice)OpenFromPlay(_playOpen,choice,"settings",Open);else if(_view!="settings")Open();
        InvalidateVisual();
    }
    public bool ValidateSettingsForPlay()
    {
        CommitEdit();if(!_settingsLoaded)LoadSettings();
        string lobby=GameLobby(),code=GetSetting("code").Replace(" ",""),host=GetSetting("server").Trim();
        // (a line written by hand that the game could not use as it stands, http:// in front: made one it can)
        if(lobby=="custom"&&OpenSmash.Core.OnlineInput.Server(host) is {} usable&&usable!=host){_iniValues["server"]=host=usable;_changedSettings.Add("server");}
        string missing=MissingOnline(lobby,code,host);
        if(PrivatePlay!=null||RoomMode)missing=null;   // (Host / Join plays without the saved lobby; a Yuzu room, without OpenSmash's)
        if(missing=="code"){Confirm("Type a lobby code","Type a lobby code: a word your friends type too.",()=>OnlineRow("code"),"OK","",main:true);return false;}
        if(missing=="server"){Confirm("Check your server","Type your friend's room code, or a server as host:port.",()=>OnlineRow("server"),"OK","",main:true);return false;}
        return SaveSettings();
    }
    /// <summary>the changed settings written; false, said and in the launcher's log when a file could not be</summary>
    bool SaveSettings()
    {
        try{WriteSettingsFiles();return true;}
        catch(Exception error){OpenSmash.Core.Updater.Log(Project.Root,"settings: not saved ("+error.Message+")");Alert("Could not save",error.Message);return false;}
    }
    // One change made and written. What cannot be saved is said and its row goes back to what the file has: kept as changed it was
    // tried again with every other row and at Play, and with a file that is read-only neither worked any more.
    // (the files changed by the game or an editor since they were read: read again, so that the page does not take its old values for theirs)
    void SaveChange(Action change)
    {
        bool outside=SettingsFilesStamp()!=_settingsStamp;string[] were=[.._changedSettings];var before=_iniValues.ToArray();
        change();
        if(SaveSettings()){if(outside)ReadSettingsAgain();else _settingsStamp=SettingsFilesStamp();return;}
        _iniValues.Clear();foreach(var (key,value) in before)_iniValues[key]=value;
        _changedSettings.Clear();_changedSettings.UnionWith(were);ReadSettingsAgain();
    }
    // Direct3D 11 (on Linux: DXVK) has shaders of its own, and Play stays shut until they are made: asked before anything is changed.
    internal const string RendererQuestion="Change the renderer?",RendererTakesHours="The first time, preparing the shaders of {0} can take hours, and Play stays closed until they are done.";
    internal static string OwnShadersOf=>RowsOf==DesktopPlatform.Linux?"DXVK":"Direct3D 11";
    bool _rendererAgreed;
    bool AsksForRenderer(string key,string value)
    {
        if(key!="renderer"||value!="direct3d11"||_rendererAgreed||GetSetting(key)==value||OpenSmash.Core.ShaderGate.Off||ShaderGate()==null)return false;
        _openDropdownKey=null;
        Confirm(RendererQuestion,UiLocale.Format(RendererTakesHours,OwnShadersOf),()=>{_rendererAgreed=true;try{ChangeSetting(key,value);}finally{_rendererAgreed=false;}},"Change");
        InvalidateVisual();return true;
    }
    public void ChangeSetting(string key,string value)
    {
        if(IsArenaRow(key)){ArenaRowSet(key,value);_openDropdownKey=null;return;}   // (SSBU Arena's own: ArenaSettingsArtwork.cs)
        if(Project==null)return;
        if(!_settingsLoaded)LoadSettings();
        // (Online mode's Yuzu room and its rows: the launcher's own files - launcher.ini, config/yuzu_client.json - not the
        // game's, so they change while a game runs too; RoomsArtwork.cs)
        if(key=="lobby"&&value==YuzuLobby)
        {
            if(!RoomsSupported)return;
            _openDropdownKey=null;
            if(GetSetting("lobby")!=YuzuLobby)
            {
                try{OpenSmash.Core.OnlineSettings.SaveRoomMode(Project.ConfigFile("launcher.ini"),true);}
                catch(Exception error) when(error is IOException or UnauthorizedAccessException){Alert("Could not save",error.Message);return;}
                _lobbyUnderRoom=GameLobby();_iniValues["lobby"]=YuzuLobby;   // (online_server.txt keeps the game's line, untouched)
            }
            if(_editingKey!=null&&!OpenSmash.Core.OnlineSettings.Shown(_editingKey,YuzuLobby)){_editingKey=null;_settingEdit.IsVisible=false;}
            InvalidateVisual();return;
        }
        if(key=="menu_sounds"){SoundsOn=value=="on";_iniValues[key]=value;_openDropdownKey=null;InvalidateVisual();return;}   // (the launcher's own: MenuSounds.cs)
        if(key=="room_password"){_iniValues[key]=value;InvalidateVisual();return;}   // (this run only: never written)
        if(key is "room_server" or "room_nickname" or "room_format")
        {
            if(key=="room_server")value=OpenSmash.Core.OnlineInput.Address(value);
            SaveChange(()=>{_iniValues[key]=value;_changedSettings.Add(key);});
            InvalidateVisual();return;
        }
        if(GameRunning) { Alert("Close the game","Close the game before changing its settings.");return; }
        if(AsksForRenderer(key,value))return;
        // (written at once and only on a choice here: closing after a game keeps the game's own language choice)
        if(key=="ui_language")
        {
            try{SetIni(Project.ConfigFile("display.ini"),null,key,value);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Alert("Could not save",UiLocale.Format("Could not save interface language: {0}",error.Message));return;}
            _iniValues[key]=value;UiLocale.Select(value);InvalidateVisual();return;
        }
        if(key=="lobby")
        {
            // (OpenSmash.Core.OnlineSettings: what the new choice does not use is reset, and written with it)
            string before=GameLobby();
            if(GetSetting("lobby")==YuzuLobby)
            {   // (leaving Yuzu room: launcher.ini forgets it, and the choice goes on from the game's own line)
                try{OpenSmash.Core.OnlineSettings.SaveRoomMode(Project.ConfigFile("launcher.ini"),false);}
                catch(Exception error) when(error is IOException or UnauthorizedAccessException){Alert("Could not save",error.Message);return;}
                _iniValues["lobby"]=before;_lobbyUnderRoom=null;
            }
            if(_editingKey!=null&&!OpenSmash.Core.OnlineSettings.Shown(_editingKey,value)){_editingKey=null;_settingEdit.IsVisible=false;}
            SaveChange(()=>
            {
                _changedSettings.UnionWith(OpenSmash.Core.OnlineSettings.Choose(_iniValues,value,before));
                // (Off there was the official servers', not the player's: from Offline on to LAN it stayed, and a room there was not announced)
                if(value=="offline"&&OpenSmash.Core.OnlineSettings.OfficialServer(before)){_iniValues["direct"]=OpenSmash.Core.OnlineSettings.DirectDefault;_changedSettings.Add("direct");}
                // (hosting keeps launcher.ini's remembered code: back to the private lobby with it)
                if(before=="host"&&value=="private"&&_iniValues.GetValueOrDefault("code","")=="")
                {_iniValues["code"]=IniValue(Project.ConfigFile("launcher.ini"),"opensmash","code")??"";_changedSettings.Add("code");}
            });
            InvalidateVisual();return;
        }
        // (shown as it is saved: a code has no spaces, and a line that starts with # is a comment to the game, a name so begun was lost)
        // (and as the game can use it: OpenSmash.Core/OnlineInput.cs. A server that is none stays as typed, and Play asks for one)
        if(key=="code")value=OpenSmash.Core.OnlineInput.LobbyCode(value);else if(key=="name")value=OpenSmash.Core.OnlineInput.Name(value);else if(key=="server")value=OpenSmash.Core.OnlineInput.Server(value)??value.Trim();
        SaveChange(()=>
        {
            _changedSettings.Add(key);
            _iniValues[key]=value;_fileAnswers=null;   // (the shaders wanted go by the renderer)
            if(key=="window_size"&&value.Split('x') is {Length:2} parts) {_iniValues["width"]=parts[0];_iniValues["height"]=parts[1];_changedSettings.UnionWith(["width","height"]);}
        });
        if(OpenSmash.Core.Arena.ArenaShared.ArenaIdOf(key)!=null)ArenaSharedChanged?.Invoke(key);
        InvalidateVisual();
    }
    void ScrollDetailsTo(float y)
    {
        if(_pressed=="modscroll"&&_modTrackH>_modThumbH)_modScroll=(int)(Math.Clamp((y-_modTrackTop-_modThumbH/2)/(_modTrackH-_modThumbH),0,1)*_modMaxScroll);
        if(_pressed=="setscroll"&&_settingsTrackH>_settingsThumbH)_settingsScroll=Math.Clamp((y-_settingsTrackTop-_settingsThumbH/2)/(_settingsTrackH-_settingsThumbH),0,1)*_settingsMaxScroll;
        InvalidateVisual();
    }
    string _editFrom="";   // (the text the box was opened with: left at that, nothing is written over what the file has meanwhile)
    void LeaveEdit() { _editRow=null;_editingKey=null;_settingEdit.IsVisible=false; }
    void CommitEdit()
    {
        string? key=_editingKey;LeaveEdit();if(key==null||(_settingEdit.Text??"")==_editFrom)return;
        ChangeSetting(key,key=="room_password"?_settingEdit.Text??"":(_settingEdit.Text??"").Trim());   // (a password's spaces are its own)
    }
    bool ActivateDetails(string id)
    {
        if(_modal!=null)return false;
        if(id.StartsWith("modopen:")&&int.TryParse(id[8..],out int row)&&row>=0&&row<_modLines.Count)
        {string group=_mods.FirstOrDefault(m=>_modLines[row].Names.Contains(m.Name))?.Group??"";if(!_openGroups.Remove(group))_openGroups.Add(group);BuildModLines();return true;}
        if(id.StartsWith("modrow:")||id.StartsWith("modtoggle:")){if(int.TryParse(id[(id.IndexOf(':')+1)..],out int switched))ModToggle(id[3]=='r'?switched-ModActionCount:switched);return true;}   // (anywhere on a mod's row: its switch)
        if(id=="setup_log"){Alert("Log",string.Join("\n",_setupLog.Split('\n',StringSplitOptions.RemoveEmptyEntries).TakeLast(12)));return true;}
        if(id=="modfind"){if(_padKey)OpenBoard("Search",_modFind,40,false,text=>{_modFind=text.Trim();ModsRefilter(true);},fresh:true);else _modFindOn=true;return true;}   // (PadBoard.cs)
        if(id=="modfind:clear"){ModsSearchOff();return true;}
        if(id.StartsWith("modshow:")){_modShow=id[8..];ModsRefilter(false);return true;}
        if(id.StartsWith("modremove:")&&int.TryParse(id[10..],out int gone)&&gone>=0&&gone<_modLines.Count)
        {_sel=ModActionCount+gone;ActionRequested?.Invoke("act:remove");return true;}   // (the x on a mod's row: that row is picked, then removed as DEL removes it - it asks first)
        if(id.StartsWith("modfolder:")&&int.TryParse(id[10..],out int mine)&&mine>=0&&mine<_modLines.Count)
        {var of=_modLines[mine];if(!HasFolder(of))return true;_sel=ModActionCount+mine;ActionRequested?.Invoke("modfolder:"+of.Names[of.Pick?Math.Clamp(of.Active,0,of.Names.Length-1):0]);return true;}   // (of a mod with colors: the folder of the chosen one)
        if(id.StartsWith("modpick:dd:")&&int.TryParse(id[11..],out int pick)&&pick>=0&&pick<_modLines.Count)
        {_openDropdownKey="modpick:"+_modLines[pick].GroupKey;_ddAt=Now;_ddFirst=-1;_dropdownHoverIndex=-1;return true;}
        if(id.StartsWith("modpick:opt:")&&int.TryParse(id[12..],out int variant))
        {var line=_modLines.FirstOrDefault(m=>"modpick:"+m.GroupKey==_openDropdownKey);if(line!=null&&variant>=0&&variant<line.Names.Length)ActionRequested?.Invoke("modvariant:"+line.Names[variant]);_openDropdownKey=null;return true;}
        if(id=="storage:save_disk"){ToggleSaveDisk();return true;}
        if(id.StartsWith("tab:")&&int.TryParse(id[4..],out int tab)){OpenSettingsPage(tab);return true;}   // (SettingsMenu.cs)
        if(id.StartsWith("tabg:")&&int.TryParse(id[5..],out int first)&&first>=0&&first<_settingsTabs.Length)   // (a group's tile: its first tab, unless the group is already open)
        {if(!_settingsOpen||TabGroup(first)!=TabGroup(_settingsTab))OpenSettingsPage(first);return true;}
        if(id.StartsWith("set:")&&int.TryParse(id.Split(':')[1],out int index)&&index>=0&&index<_settings.Length)
        {
            var setting=_settings[index];var words=id.Split(':');
            if(!SettingOn(setting)||setting.Key is "arena_about" or "arena_progress"){Refuse(Key.Right);return true;}   // (a dimmed row, or one that only tells something)
            if(setting.Action!=null){if(setting.Key=="arena_cancel")ArenaStop();else if(SettingOn(setting))ActionRequested?.Invoke(setting.Action);return true;}
            if(words.Length==4&&words[2]=="opt"&&int.TryParse(words[3],out int option)&&option>=0&&option<setting.Values.Length)
            {ChangeSetting(setting.Key,setting.Values[option]);_openDropdownKey=null;return true;}
            if(setting.Key=="pads"){ActionRequested?.Invoke("settings:pads");return true;}
            int longest=setting.Key switch{"room_server" or "server"=>255,"room_nickname"=>20,"room_password"=>128,"name" or "code"=>32,_=>64};   // (a name, a code: as many as the game keeps, net_relay.c NAME_LEN)
            if(setting.Text&&_padKey){string key=setting.Key;string from=_iniValues.GetValueOrDefault(key,"");OpenBoard(setting.Label,from,longest,key=="room_password",v=>{if(v!=from)ChangeSetting(key,key=="room_password"?v:v.Trim());});return true;}   // (PadBoard.cs)
            if(setting.Text&&_editRects.TryGetValue(setting.Key,out var rect))
            {CommitEdit();_editingKey=setting.Key;
             // (Room password: masked; a room's address can be a long host name, its nickname 20 characters - YuzuRoomSettings)
             _settingEdit.PasswordChar=setting.Key=="room_password"?'\u2022':default;_settingEdit.MaxLength=longest;
             _settingEdit.Text=_iniValues.GetValueOrDefault(setting.Key,"");_editFrom=_settingEdit.Text??"";FitSettingEdit(rect);_settingEdit.IsVisible=true;_settingEdit.Focus();_settingEdit.SelectAll();return true;}
            if(IsSwitch(setting)){if(SettingOn(setting))ChangeSetting(setting.Key,_iniValues.GetValueOrDefault(setting.Key,setting.Values[0])==setting.Values[0]?setting.Values[1]:setting.Values[0]);return true;}   // (On / Off: flipped, no list)
            if(_pillRows.Contains(setting.Key)){StepSetting(setting,1,true);return true;}   // (every choice is on the row: the next one)
            // (the keyboard's highlight starts on the current choice, as the Windows launcher's: Up / Down step from it)
            if(!setting.Slider){_openDropdownKey=_openDropdownKey==setting.Key?null:setting.Key;_ddAt=Now;_ddFirst=-1;_dropdownHoverIndex=Math.Max(0,Array.IndexOf(setting.Values,GetSetting(setting.Key)));}
            return true;
        }
        return false;
    }
    async Task StorageStatusAsync()
    {
        if(Project==null||_storageBusy)return;_storageBusy=true;_storageText="Looking…";_storageFailed=null;_saveDisk=null;bool ok=false;
        try
        {
            var lines=new List<string>();int code=await ProcessRunner.Run(new Command(Project.Python,[Project.PathIn("tools","data_location.py")],Project.Root),lines.Add,CancellationToken.None);
            ok=code==0;_storageText=ok?string.Join("\n",lines):NoFolders;   // (half of the install gone: the program's own words are for the log)
            if(!ok)OpenSmash.Core.Updater.Log(Project.Root,"where the folders are: "+string.Join("\n",lines));
        }
        catch(Exception error){_storageText=NoFolders;OpenSmash.Core.Updater.Log(Project.Root,"where the folders are: "+error.Message);}
        finally{_storageBusy=false;if(!ok)_storageFailed=_settingsPageAt;InvalidateVisual();}
    }
    /// <summary>the folders are on their way to another drive, which takes minutes</summary>
    public void MovingStorage(string to) { _storageBusy=true;_storageText=OpenSmash.Launcher.UiLocale.Format("Moving the game's files to {0}. Keep the launcher open.",to);InvalidateVisual(); }
    const string NoFolders="Can't tell where the game's folders are.";
    double? _storageFailed;   // (the page as it was opened when the folders could not be read)
    public void SetStorageProgress(string text) { _storageText=text;_storageBusy=true;InvalidateVisual(); }
    public void SetStorageResult(string text) { _storageText=text;_storageFailed=null;_storageBusy=false;InvalidateVisual(); }

    // Storage's "Save disk space" (config/save_disk.txt, OpenSmash.Core DiskSpace.cs; the Windows launcher's
    // ToggleSaveDisk): read once, written at once like the other switches. On every system, and on by default since 0.6.4.
    internal bool SaveDiskSupported=true;
    internal Action<bool>? SaveDiskChanged;   // (MainWindow.UpdateBuild.cs: turned on, the old copy of the game's data can go; off, it stays)
    bool? _saveDisk;
    string _saveText="",_ownFile="";double _saveReadAt=double.NegativeInfinity;   // (what the switch does here, and the update file while the game reads it: MainWindow.GameSource.cs)
    /// <summary>the row and the update file are read again</summary>
    public void ReadSaveRow(){_saveDisk=null;_saveReadAt=double.NegativeInfinity;InvalidateVisual();}
    void LookAtSaveRow()   // (files: not at every frame)
    {
        if(Project==null||Math.Abs(Now-_saveReadAt)<=2)return;
        _saveReadAt=Now;_saveText=OpenSmash.Core.CopyCleanup.About(Project.Root,OpenSmash.Launcher.UiLocale.Text) is {Length:>0} copy?copy:OpenSmash.Core.DiskSpace.About(Project.Root);_ownFile=OpenSmash.Core.GameSource.Spare(Project.Root);
    }
    internal bool SaveDiskOn=>_saveDisk??=Project!=null&&OpenSmash.Core.DiskSpace.Saving(Project.Root);
    void ToggleSaveDisk()
    {
        if(Project==null)return;
        bool on=!SaveDiskOn;
        try{OpenSmash.Core.DiskSpace.SetSaving(Project.Root,on);_saveDisk=on;_saveReadAt=double.NegativeInfinity;SaveDiskChanged?.Invoke(on);}
        catch(Exception e) when (e is IOException or UnauthorizedAccessException){Alert("Could not save",e.Message);}
    }
    public void SetUpdateResult(string state,string message,string local="",string head="",int behind=0)
    {_updateState=state;_updateMessage=message;_updateLocal=local;_updateHead=head;_updateBehind=behind;_updateChecking=state=="checking";_updateApplying=state=="updating";InvalidateVisual();}
    static string ShortCommit(string value)=>value.Length>8?value[..8]:value;
    public void SetMods(string json)
    {
        using var doc=JsonDocument.Parse(json);
        PluginBuildReason=Str(doc.RootElement,"needs_build");VanillaBuildReason=Str(doc.RootElement,"needs_build_vanilla");PluginRefreshReason=Str(doc.RootElement,"needs_refresh");PluginMustUpdate=Bool(doc.RootElement,"must_update")??false;
        _modPictures.Clear();   // (only where they are: ModPictures.cs reads the one that is looked at)
        _mods.Clear();_modLines.Clear();_stdPlugins.Clear();
        if(doc.RootElement.TryGetProperty("plugins",out var plugins))foreach(var item in plugins.EnumerateArray())_stdPlugins.Add((Str(item,"name"),Str(item,"version"),Bool(item,"fetched")??false,Str(item,"status"),Str(item,"source")));
        if(doc.RootElement.TryGetProperty("mods",out var mods))foreach(var item in mods.EnumerateArray())
        {
            string name=Str(item,"name"),title=Str(item,"title");if(title=="")title=name;
            if(HdrFiles?.OwnsFolder(name)==true)continue;   // (HDR has its own menu on Play. tools/mods.py leaves it out too; one from before that did not)
            bool on=Bool(item,"enabled")??true;
            string group=Str(item,"group");
            _mods.Add(new ModInfo{Name=name,Title=title,GamebananaId=Str(item,"gamebanana") is {Length:>0} mod?mod:Str(item,"gamebanana_item"),FileId=item.TryGetProperty("file_id",out var file)&&file.ValueKind is JsonValueKind.Number or JsonValueKind.String?file.ToString():"",Enabled=on,Plugin=item.TryGetProperty("plugins",out var own)&&own.ValueKind==JsonValueKind.Array&&own.GetArrayLength()>0,Group=group,Part=Str(item,"part"),GroupTitle=Str(item,"group_title"),Author=Str(item,"author"),Category=Str(item,"category"),Kind=Str(item,"kind"),About=Str(item,"about"),Online=Str(item,"online"),Code=Str(item,"code"),Pick=Bool(item,"pick")??false,Variant=Str(item,"variant"),Skipped=(int)(Num(item,"skipped")??0)});
            string picture=Str(item,"picture"),image=Str(item,"image");long written=0;
            try{if(picture!="")written=File.GetLastWriteTimeUtc(picture).Ticks;}catch(IOException){}
            _modPictures[name]=new(picture,image,Str(item,"thumb"),written);
            if(group!=""&&(!_modPictures.TryGetValue("g:"+group,out var pack)||pack.File==""&&pack.Url==""))_modPictures["g:"+group]=new(picture,image,Str(item,"group_thumb"),written);
        }
        // (the code patches' switch does nothing without a mod: on its own it hid that there are none, and what to do about it)
        if(!HasMods)_mods.Clear();
        BuildModLines();ModsArrived();_modsChecked=true;InvalidateVisual();
    }
    public string[] ModNames(int index)=>index>=0&&index<_modLines.Count?_modLines[index].Names:[];
    public string[] SelectedModNames=>ModNames(_sel-ModActionCount);
    const string PluginsReady="Community plugins are ready";
    public void PluginActivity(bool running,string text="",bool failed=false)
    {_setupModding=running;_setupStep=running?"Downloading the community plugins":failed?"Download stopped":PluginsReady;if(running&&text==""){_setupLog="";_setupProgress=0;}_setupSaid=text;if(text!=""){_setupLog+=text+"\n";_setupProgress=Math.Min(95,_setupProgress+10);}if(!running&&!failed)_setupProgress=100;InvalidateVisual();}
}
