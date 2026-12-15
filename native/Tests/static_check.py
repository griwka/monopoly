#!/usr/bin/env python3
"""Portable checks. These are structural checks, not a C# compiler or WinUI runtime."""
from pathlib import Path
import hashlib, re, sys, zipfile, xml.etree.ElementTree as ET, csv
root=Path(__file__).resolve().parents[1]; client=root/'Alo.Client'; xns='{http://schemas.microsoft.com/winfx/2006/xaml}'
checks=[]
def check(name,condition,detail=''):
    checks.append((name,bool(condition),str(detail)));print(('PASS ' if condition else 'FAIL ')+name+(f' — {detail}' if detail else ''))
def source_files(pattern):
    return sorted(p for p in client.rglob(pattern)
                  if p.is_file() and not {'bin', 'obj'} & set(p.relative_to(client).parts))

xamls=source_files('*.xaml'); docs={}
for p in xamls:
    try: docs[p]=ET.parse(p);check('XML '+p.name,True)
    except ET.ParseError as exc: check('XML '+p.name,False,exc)
cs='\n'.join(p.read_text(encoding='utf-8-sig') for p in source_files('*.cs'))
keys={el.get(xns+'Key') for d in docs.values() for el in d.iter() if el.get(xns+'Key')}
events={'Click','SelectionChanged','KeyDown','PrimaryButtonClick','SecondaryButtonClick','Loaded','TextChanged','Checked','Unchecked','ValueChanged','Opened','Closing','Toggled'}
handlers=[]; missing_assets=[]; missing_keys=[]
for p,doc in docs.items():
    names=[el.get(xns+'Name') for el in doc.iter() if el.get(xns+'Name')];check('XAML unique names '+p.name,len(names)==len(set(names)),len(names))
    for el in doc.iter():
        for k,v in el.attrib.items():
            if k in events: handlers.append((p.name,v))
            if v.startswith('ms-appx:///Assets/') and not (client/v.removeprefix('ms-appx:///')).is_file():missing_assets.append(v)
            if '{StaticResource ' in v:
                for key in re.findall(r'\{StaticResource ([^}]+)\}',v):
                    if key not in keys:missing_keys.append(key)
check('XAML event names resolve in C#',all(re.search(r'\b'+re.escape(h)+r'\s*\(',cs) for _,h in handlers),len(handlers))
check('XAML StaticResource keys exist',not missing_keys,missing_keys or len(keys))
check('XAML packaged asset paths exist',not missing_assets,missing_assets or 'all literal paths')
# Verify asset IDs against the actual model arrays and source archive.
model=(client/'Models/SocialState.cs').read_text(encoding='utf-8-sig');
for key,folder,expected in [('EmojiIds','Emoji',24),('StickerIds','Stickers',12),('AvatarIds','Avatars',15),('FrameIds','Frames',10)]:
    line=re.search(r'\b'+key+r'\s*=\s*\[(.*?)\];',model).group(1);names=[n for n in re.findall(r'"([^"]+)"',line) if n!='none'];actual={p.stem for p in (client/'Assets'/folder).glob('*.png')};check(key+' set matches packaged PNGs',len(names)==expected and set(names)==actual,len(actual))
banners={p.stem for p in (client/'Assets/Banners').glob('*.png')};expected_banners={c+'-'+s for c in ['coral','ember','glacier','lunar','moss','orchid'] for s in ['dunes','glass','night','orbit','signal']};check('banner IDs',banners==expected_banners,len(banners))
asset_checks=[]
with zipfile.ZipFile(root/'References/Alo-Master-Kit.zip') as archive:
    check('original Master Kit ZIP CRC',archive.testzip() is None,len(archive.namelist()))
    for kit in ['Visual','Motion','UI','Sound','Interaction','Profile','Theme','Stream','Desktop']:
        check('Master Kit includes '+kit,any(kit.lower()+'-kit' in n.lower() for n in archive.namelist()))
    matches=[n for n in archive.namelist() if '/Original-Archives/' in '/'+n and n.endswith('Alo-Profile-Kit.zip')]
    if matches:
        import io
        with zipfile.ZipFile(io.BytesIO(archive.read(matches[0]))) as profile:
            for n in profile.namelist():
                p=Path(n)
                if p.suffix=='.png' and p.parent.name in ['avatars','banners','frames']:
                    dst=client/'Assets'/p.parent.name.capitalize()/p.name
                    asset_checks.append(dst.is_file() and dst.read_bytes()==profile.read(n))
        check('profile PNGs byte-identical to original kit',len(asset_checks)==55 and all(asset_checks),len(asset_checks))
    else:check('profile original archive found',False)
# Actual command coverage inventory. No claim about runtime behavior.
commands=(client/'Services/Commands.cs').read_text(encoding='utf-8-sig');enum=set(re.search(r'enum UiAction\s*\{([^}]+)\}',commands).group(1).replace(' ','').split(','));uses=set(re.findall(r'UiAction\.(\w+)',cs));test=(root/'Alo.Core.Tests/Program.cs').read_text(encoding='utf-8-sig');testuses=set(re.findall(r'UiAction\.(\w+)',test));
check('all referenced command names declared',(uses|testuses)<=enum,sorted((uses|testuses)-enum))
check('Stage 3 UI command connections',all(x in uses for x in ['SignInNickname','SignInPassword','CreateCommunity','JoinCommunity','Invite','CreateChannel','RenameChannel','AcceptFriend','DeclineFriend','SendFriendRequest','OpenDm','SendMessage','React','DeleteMessage','UploadAttachment','DownloadAttachment','SendSticker','Search','UpdateProfile','StartCall','SimulateIncomingCall','AcceptCall','DeclineCall','EndCall']))
case_names=re.findall(r'await Check\("([^"]+)"',test)
legacy_count=sum(not name.startswith('M02-') for name in case_names)
m02_count=sum(name.startswith('M02-') for name in case_names)
check('regression cases present',legacy_count==85 and m02_count==18,f'{legacy_count} legacy + {m02_count} M02')
for p in [client/'Alo.Client.csproj',root/'Alo.Core.Tests/Alo.Core.Tests.csproj']:
    try: d=ET.parse(p);check('project XML '+p.name,True)
    except ET.ParseError as ex:check('project XML '+p.name,False,ex)
for p in [client/'Models/Participant.cs',client/'Models/SocialState.cs',client/'Services/Commands.cs']:
    check('test project links actual '+p.name,p.name in (root/'Alo.Core.Tests/Alo.Core.Tests.csproj').read_text(encoding='utf-8-sig'))
check('native project dependency WinUI', '<UseWinUI>true</UseWinUI>' in (client/'Alo.Client.csproj').read_text(encoding='utf-8-sig'))
check('no WebView/Electron references in native sources',not re.search(r'\b(WebView2|Electron)\b',cs+'\n'.join(p.read_text(encoding='utf-8-sig') for p in xamls)))
# Verify encoded file headers and decode PNGs when Pillow is installed.
try:
    from PIL import Image
    invalid=[]; count=0
    for p in (client/'Assets').rglob('*.png'):
        count+=1
        try:
            with Image.open(p) as im:im.verify()
        except Exception as e:invalid.append(str(p)+': '+str(e))
    check('PNG decoder verification',not invalid,invalid or count)
except ImportError:print('SKIP PNG decode (Pillow not installed)')
# ZIP resource files remain original; no native render attempted.
print(f'RESULT {sum(ok for _,ok,_ in checks)}/{len(checks)} structural checks passed')
print('NOT EXECUTED: C# build, C# behavioral test runner, WinUI launch/UI interaction, Windows DPI, EXE installer.')
sys.exit(0 if all(ok for _,ok,_ in checks) else 1)
