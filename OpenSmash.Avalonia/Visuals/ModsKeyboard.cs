using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    int _modTile;   // (the tile Up goes back to)
    bool HandleModsKey(Key key)
    {
        if(key is not(Key.Up or Key.Down or Key.Left or Key.Right)||_openDropdownKey!=null)return ModsKey(key);
        if(_view=="mods")PickedMod();   // (the pointer may have picked something since)
        var before=(_sel,_modBar,_modPart);
        if(!ModsKey(key))return false;
        if(before==(_sel,_modBar,_modPart))Bump(key);   // (nothing further that way: Feel.cs)
        return true;
    }
    // The next row stays in view too: it says that the list goes on, and a held key never runs out of the list.
    void ModShowRow(int row)
    {
        int top=_modLines.Take(row).Sum(m=>m.RowH),bottom=top+_modLines[row].RowH,view=(int)ModListView;
        if(row>0)top-=_modLines[row-1].RowH;if(row+1<_modLines.Count)bottom+=_modLines[row+1].RowH;
        if(top<_modScroll)_modScroll=top;else if(bottom>_modScroll+view)_modScroll=Math.Max(0,bottom-view);
    }
    // As many rows further as the page shows; from the first one up to the tiles, and from the tiles or the tabs into the list.
    bool JumpMods(int way)
    {
        int picked=PickedMod(),last=_modLines.Count-1;if(last<0)return false;
        _hover=_modHover="";bool above=_modBar!=""||_sel<ModActionCount;
        if(above&&way<0){if(_modBar=="")return false;(_modBar,_sel)=("",_modTile);return true;}
        if(!above&&way<0&&picked<=0){(_modPart,_sel)=("",_modTile);return true;}
        if(!above&&way>0&&picked>=last)return false;
        if(above&&_modBar=="")_modTile=_sel;
        int rows=Math.Max(1,(int)(ModListView/Math.Max(1,_modLines[Math.Max(0,picked)].RowH))-1),to=above?0:Math.Clamp(picked+way*rows,0,last);
        (_modBar,_modPart,_sel)=("","",ModActionCount+to);ModShowRow(to);return true;
    }
    bool ModsKey(Key key)
    {
        if(_openDropdownKey?.StartsWith("modpick:")==true)
        {
            var line=_modLines.FirstOrDefault(m=>"modpick:"+m.GroupKey==_openDropdownKey);
            if(line==null){_openDropdownKey=null;return true;}
            if(key is Key.Up or Key.Down){int was=_dropdownHoverIndex;_dropdownHoverIndex=ListStep(was+(key==Key.Up?-1:1),line.Names.Length);if(_dropdownHoverIndex==was)Bump(key);}
            if(key==Key.Enter&&_dropdownHoverIndex>=0&&_dropdownHoverIndex<line.Names.Length){ActionRequested?.Invoke("modvariant:"+line.Names[_dropdownHoverIndex]);_openDropdownKey=null;Sound(MenuSound.Choose);}
            if(key==Key.Escape)_openDropdownKey=null;
            return true;
        }
        if(_view=="setup_modding")
        {
            if(key is Key.Left or Key.Right){(_keys,_hover)=(true,"");if(_sel<PluginTiles.Length)_sel=Math.Clamp(_sel+(key==Key.Right?1:-1),0,PluginTiles.Length-1);return true;}   // (the log's button is alone in its row)
            if(key==Key.Enter){string id=PluginActionIds[Math.Clamp(_sel,0,PluginActionIds.Length-1)];if(id=="setup_log"||!_setupModding&&!(id=="act:rebuild"&&Busy))Activate(id);return true;}
            if(key==Key.Down&&HasSetupLog)(_keys,_hover,_sel)=(true,"",PluginTiles.Length);
            if(key==Key.Up&&_sel>=PluginTiles.Length)(_keys,_hover,_sel)=(true,"",0);
            return key is Key.Up or Key.Down;
        }
        int picked=PickedMod();
        if(key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            _keys=true;_hover=_modHover="";
            bool level=key is Key.Left or Key.Right;int way=key is Key.Right or Key.Down?1:-1;
            var bar=ModBarIds();
            if(bar.Length==0)_modBar="";   // (the last mod went while a button over the list was chosen: a controller has none there)
            if(_modBar!="")
            {
                if(level)_modBar=bar[Math.Clamp(Array.IndexOf(bar,_modBar)+way,0,bar.Length-1)];
                else if(way<0)(_modBar,_sel)=("",_modTile);
                else if(_modLines.Count>0)(_modBar,_modPart,_sel)=("","",ModActionCount);
            }
            else if(_sel<ModActionCount)
            {
                if(level)_modTile=_sel=Math.Clamp(_sel+way,0,ModActionCount-1);
                else if(way>0&&bar.Length>0){_modTile=_sel;_modBar=_mods.Count>0?"modshow:"+_modShow:"act:open";}
            }
            else if(level)
            {
                var parts=ModParts(_modLines[picked]);
                _modPart=parts[Math.Clamp(Array.IndexOf(parts,_modPart)+way,0,parts.Length-1)];
            }
            else if(way<0&&picked<=0){_modPart="";_modBar="modshow:"+_modShow;}
            else {_sel=ModActionCount+ListStep(picked+way,_modLines.Count);if(!ModParts(_modLines[_sel-ModActionCount]).Contains(_modPart))_modPart="";}
            if(_modBar==""&&_sel>=ModActionCount&&_modLines.Count>0)ModShowRow(Math.Clamp(_sel-ModActionCount,0,_modLines.Count-1));
            return true;
        }
        if(key==Key.Back&&_modFind.Length>0){_modFind=_modFind[..^1];ModsRefilter(true);return true;}
        if(key==Key.Delete&&_sel>=ModActionCount&&_modBar==""&&!Busy){ActionRequested?.Invoke("act:remove");return true;}
        if(key==Key.Enter)
        {
            if(_modBar!="")Activate(_modBar);
            else if(_sel<ModActionCount){if(ModActionIds[_sel]!="act:add"||!Busy)Activate(ModActionIds[_sel]);}
            else if(picked>=0)
            {
                Activate(_modPart switch{"remove"=>"modremove:","folder"=>"modfolder:","pick"=>"modpick:dd:","open"=>"modopen:",_=>"modtoggle:"}+picked);
                if(_modPart=="pick")_dropdownHoverIndex=_modLines[picked].Active;
            }
            return true;
        }
        return false;
    }
}
