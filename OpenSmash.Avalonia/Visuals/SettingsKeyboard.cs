using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const int SettingsDropdownRows=8;
    bool ScrollSettingsDropdown(double delta)
    {
        if(_modal!=null||_openDropdownKey==null)return false;
        var setting=_settings.FirstOrDefault(s=>s.Key==_openDropdownKey);
        if(setting==null)return false;
        if(_ddFirst<0)_ddFirst=Math.Max(0,Array.IndexOf(setting.Values,GetSetting(setting.Key))-SettingsDropdownRows/2);
        _ddFirst=Math.Clamp(_ddFirst-(int)Math.Sign(delta)*(int)Math.Ceiling(Math.Abs(delta)*3),0,Math.Max(0,setting.Values.Length-SettingsDropdownRows));
        _dropdownHoverIndex=-1;
        return true;
    }

    // The row's next or last choice, in the order the row shows them.
    void StepSetting(Setting setting,int step,bool round=false)
    {
        int n=setting.Values.Length,at=Array.IndexOf(setting.Values,GetSetting(setting.Key));
        if(n==0)return;
        int to=round?((at+step)%n+n)%n:Math.Clamp(at+step,0,n-1);
        if(to!=at)ChangeSetting(setting.Key,setting.Values[to]);
    }

    bool HandleSettingsKey(Key key)
    {
        if(HandleEditKey(key) is bool held)return held;   // (SettingsEdit.cs)
        if(SettingsSide&&HandleColumnKey(key) is bool done)return done;   // (SettingsColumn.cs)
        if(!_settingsOpen)return HandleSettingsTilesKey(key);   // (SettingsMenu.cs)
        if(key is Key.PageUp or Key.PageDown&&_openDropdownKey!=null)return true;   // (its own list is open: the page under it stays, as with every other list)
        if(key is Key.PageUp or Key.PageDown){_keys=true;StepSettingsPage(key==Key.PageUp?-1:1);return true;}   // (PadMenu.cs)
        if(HandleFocusKey(key))return true;   // (Update and Storage: their buttons)
        var visible=GetVisibleSettings();
        // (only a row of the tab shown: a tab without rows - Update, Storage - kept the last tab's _sel, and Enter or
        // Left / Right acted on that hidden row)
        int start=SectionStart(_settingsTab),count=_settingsTabs[_settingsTab].SettingKeys.Count(SettingVisible);
        var selected=_sel>=start&&_sel<start+count?visible[_sel]:null;
        if(_openDropdownKey!=null)
        {
            var setting=_settings.FirstOrDefault(s=>s.Key==_openDropdownKey);
            if(key==Key.Escape){_openDropdownKey=null;return true;}
            if(setting!=null&&key is Key.Up or Key.Down)
            {int was=_dropdownHoverIndex;_dropdownHoverIndex=ListStep(was+(key==Key.Up?-1:1),setting.Values.Length);if(_dropdownHoverIndex==was)Bump(key);return true;}
            if(setting!=null&&key==Key.Enter&&_dropdownHoverIndex>=0&&_dropdownHoverIndex<setting.Values.Length)
            {ChangeSetting(setting.Key,setting.Values[_dropdownHoverIndex]);_openDropdownKey=null;Sound(MenuSound.Choose);return true;}
        }
        if(key==Key.Escape){if(!BackToPlay())CloseSettingsPage();return true;}   // (PlayReturn.cs)
        if(key is Key.Up or Key.Down)
        {
            _keys=true;int last=Math.Max(start,start+count-1),dir=key==Key.Up?-1:1;
            // (the next row that is on: a dimmed row - Offline's Your name - shows no highlight and does nothing)
            int next=Math.Clamp(_sel,start,last);for(int n=next+dir;n>=start&&n<=last;n+=dir)if(SettingOn(visible[n])){next=n;break;}
            if(next==_sel&&GoesRound)for(int n=dir>0?start:last;n>=start&&n<=last&&n<visible.Length;n+=dir)if(SettingOn(visible[n])){next=n;break;}   // (PadMenu.cs)
            if(next==_sel)Bump(key);   // (Feel.cs)
            _sel=next;
            // (a section's first row brings its heading into view with it)
            if(_sel<_rowTop.Length){float top=_rowTop[_sel]-(_sel<_rowHeadH.Length?_rowHeadH[_sel]:0),bottom=_rowTop[_sel]+_settingsRowH;if(top<_settingsScroll)_settingsScroll=top;else if(bottom>_settingsScroll+_settingsViewH)_settingsScroll=Math.Clamp(bottom-_settingsViewH,0,_settingsMaxScroll);}
            return true;
        }
        if(key is Key.Left or Key.Right)
        {
            _keys=true;
            if(selected!=null)Bump(key);   // (nothing is changed before it was chosen: SettingsEdit.cs)
            else if(SettingsSide)Bump(key);   // (the categories are in the column, SettingsColumn.cs: Right went on to the next one)
            else   // (a group's pages: Update, Storage)
            {
                var pages=SettingsGroupMembers(_settingsTab);int to=Array.IndexOf(pages,_settingsTab)+(key==Key.Left?-1:1);
                if(to>=0&&to<pages.Length)OpenSettingsPage(pages[to]);else Bump(key);
            }
            return true;
        }
        if(key==Key.Enter)
        {
            if(_settingsTabs[_settingsTab].Name.Equals("Update",StringComparison.OrdinalIgnoreCase))Activate(_updateState=="available"?"update:apply":"update:check");
            else if(_settingsTabs[_settingsTab].Name=="DLC")Activate("dlc:files");
            else if(selected!=null&&SettingOn(selected)&&(selected.Slider||_pillRows.Contains(selected.Key))){_openDropdownKey=null;StartEdit(selected.Key,HeldValue(selected));}
            else if(selected!=null&&!selected.Slider)Activate("set:"+Array.IndexOf(_settings,selected));
            return true;
        }
        return false;
    }
}
