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

    bool HandleSettingsKey(Key key)
    {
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
            {_dropdownHoverIndex=Math.Clamp(_dropdownHoverIndex+(key==Key.Up?-1:1),0,setting.Values.Length-1);return true;}
            if(setting!=null&&key==Key.Enter&&_dropdownHoverIndex>=0)
            {ChangeSetting(setting.Key,setting.Values[_dropdownHoverIndex]);_openDropdownKey=null;return true;}
        }
        if(key is Key.Up or Key.Down)
        {
            _keys=true;int last=Math.Max(start,start+count-1),dir=key==Key.Up?-1:1;
            // (the next row that is on: a dimmed row - Offline's Your name - shows no highlight and does nothing)
            int next=Math.Clamp(_sel,start,last);for(int n=next+dir;n>=start&&n<=last;n+=dir)if(SettingOn(visible[n])){next=n;break;}
            _sel=next;
            // (a section's first row brings its heading into view with it)
            if(_sel<_rowTop.Length){float top=_rowTop[_sel]-(_sel<_rowHeadH.Length?_rowHeadH[_sel]:0),bottom=_rowTop[_sel]+_settingsRowH;if(top<_settingsScroll)_settingsScroll=top;else if(bottom>_settingsScroll+_settingsViewH)_settingsScroll=Math.Clamp(bottom-_settingsViewH,0,_settingsMaxScroll);}
            return true;
        }
        if(key is Key.Left or Key.Right)
        {
            _keys=true;
            if(selected?.Slider==true)
            {int.TryParse(GetSetting(selected.Key),out int value);ChangeSetting(selected.Key,Math.Clamp(value+(key==Key.Left?-5:5),0,100).ToString());}
            else{CommitEdit();_settingsTab=(_settingsTab+(key==Key.Left?_settingsTabs.Length-1:1))%_settingsTabs.Length;_sel=SectionStart(_settingsTab);_settingsScroll=0;_openDropdownKey=null;}
            return true;
        }
        if(key==Key.Enter)
        {
            if(_settingsTabs[_settingsTab].Name.Equals("Update",StringComparison.OrdinalIgnoreCase))ActionRequested?.Invoke(_updateState=="available"?"update:apply":"update:check");
            else if(selected!=null&&!selected.Slider)Activate("set:"+Array.IndexOf(_settings,selected));
            return true;
        }
        return false;
    }
}
