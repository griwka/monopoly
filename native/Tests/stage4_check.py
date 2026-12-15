#!/usr/bin/env python3
# Structural/resource checks only. Behavioral tests are in Alo.Core.Tests.
from pathlib import Path
import re, json, zipfile, io, wave, hashlib, sys, xml.etree.ElementTree as ET
r=Path(__file__).resolve().parents[1]; c=r/'Alo.Client'; checks=[]
def check(name,ok,detail=''):
 checks.append(bool(ok)); print(('PASS ' if ok else 'FAIL ')+name+(f' — {detail}' if detail else ''))
s=(c/'Models/SettingsState.cs').read_text(encoding='utf-8-sig'); main=(c/'MainWindow.Stage4.cs').read_text(encoding='utf-8-sig'); x=(c/'Controls/SettingsDialog.xaml').read_text(encoding='utf-8-sig'); code=(c/'Controls/SettingsDialog.xaml.cs').read_text(encoding='utf-8-sig'); service=(c/'Services/SoundService.cs').read_text(encoding='utf-8-sig')
manifest=json.loads((c/'Assets/Sounds/manifest.json').read_text(encoding='utf-8-sig')); ids={v['id'] for v in manifest['sounds']}; declared=set(re.findall(r'"([\w-]+)"',re.search(r'SoundIds=\[(.*?)\]',s).group(1))); themes=set(re.findall(r'"([\w-]+)"',re.search(r'ThemeIds=\[(.*?)\]',s).group(1)))
check('28 distinct sound IDs match manifest',len(ids)==28 and ids==declared)
check('20% first-launch default',bool(re.search(r'EventVolume\s*\{get;init;\}\s*=20;',s)))
check('all 28 WAV files available',set(p.stem for p in (c/'Assets/Sounds').glob('*.wav'))==ids)
errors=[]
for id in ids:
 try:
  with wave.open(str(c/'Assets/Sounds'/f'{id}.wav'),'rb') as f:
   assert f.getframerate()==48000 and f.getsampwidth()==2 and f.getnchannels()==1 and f.getnframes()>0
   assert len(f.readframes(f.getnframes()))==f.getnframes()*2
 except Exception as e: errors.append(id+': '+repr(e))
check('WAV headers and complete PCM payloads',not errors,errors or '28 PCM mono 48kHz')
check('12 themes match declared IDs',len(themes)==12 and themes=={p.stem for p in (c/'Assets/Themes').glob('*.json')})
valid=[]
for p in (c/'Assets/Themes').glob('*.json'):
 t=json.loads(p.read_text(encoding='utf-8-sig')); valid.append(t['id']==p.stem and t['mode'] in ['dark','light'] and set(t['colors'])=={'bg','rail','side','panel','text','muted','accent','green','red','purple'} and all(re.fullmatch(r'#[0-9A-Fa-f]{6}',v) for v in t['colors'].values()))
check('theme color schema',all(valid),len(valid))
expected=json.loads((r/'Tests/Fixtures/soft-hybrid.sha256.json').read_text(encoding='utf-8'))
check('28 pinned Hybrid Final WAV hashes',set(expected)=={id+'.wav' for id in ids} and
      all(hashlib.sha256((c/'Assets/Sounds'/name).read_bytes()).hexdigest()==digest for name,digest in expected.items()))
with zipfile.ZipFile(r/'References/Alo-Master-Kit.zip') as m:
 th=next(n for n in m.namelist() if n.endswith('/Alo-Theme-Kit.zip'))
 with zipfile.ZipFile(io.BytesIO(m.read(th))) as a:
  check('theme JSON byte-identical to Theme Kit',all((c/'Assets/Themes'/f'{id}.json').read_bytes()==a.read(f'Alo-Theme-Kit/themes/{id}.json') for id in themes))
check('native settings dialog and navigation',all(v in x for v in ['VoiceSettings','SoundSettings','ThemeSettings','StreamSettings','ProfileSettings']))
check('sound preview built from actual manifest',all(v in code for v in ['GetProperty("sounds")','ToggleSwitch','PreviewSound(id,EventLevel.Value)','soundToggles.ToDictionary']))
check('sound volume applied as fraction and honors enable flag', 'state.EventVolume/100' in ''.join(service.split()) and '!state.SoundEnabled(id)' in service)
check('storage uses temporary file and atomic replacement',all(v in s for v in ['File.WriteAllText(temp','File.Move(temp,path,true)','SettingsRules.Valid','JsonSerializer.Deserialize']))
check('settings command wired',all(v in main for v in ['UiAction.SaveSettings','Persist(next','ApplyTheme()']))
picker=(c/'Controls/SourcePicker.xaml.cs').read_text(encoding='utf-8-sig')
online=(c/'MainWindow.OnlineStream.cs').read_text(encoding='utf-8-sig')
check('source preferences read by native picker',
      'new SourcePicker(commands,capture,settings)' in (c/'MainWindow.xaml.cs').read_text(encoding='utf-8-sig')
      and 'new SourcePicker(change ? expected.Voice.Share.Options : null, settings, catalog,' in online
      and all(f'preferences?.{name}' in picker for name in ('Resolution','Fps','Bitrate','ShareAudio'))
      and 'Bitrate.SelectedItem = rate' in picker)
check('peer volume and profile persistence wired','SavePeerLevels' in (c/'MainWindow.xaml.cs').read_text(encoding='utf-8-sig') and 'RestoreDemoProfile(AuthName.Text)' in (c/'MainWindow.Stage3.cs').read_text(encoding='utf-8-sig') and 'RememberProfile()' in (c/'MainWindow.Stage3.cs').read_text(encoding='utf-8-sig'))
check('native motion checks local and OS preferences','!settings.Motion' in main and 'AnimationsEnabled' in main and 'Storyboard' in main)
check('native sliders use full available width',all(e.get('HorizontalAlignment')=='Stretch' for e in ET.fromstring(x).iter() if e.tag.endswith('}Slider')))
check('microphone denied and retry controls exist',all(v in code for v in ['permission_denied','device_lost','OtherMicClick','TestMicrophone']))
check('test project links actual persistence code','SettingsState.cs' in (r/'Alo.Core.Tests/Alo.Core.Tests.csproj').read_text(encoding='utf-8-sig'))
check('24 new functional scenarios present',len(re.findall(r'await Check\("S4-',(r/'Alo.Core.Tests/Program.cs').read_text(encoding='utf-8-sig')))==24)
print(f'RESULT {sum(checks)}/{len(checks)} structural/resource checks passed; no WinUI runtime or C# execution.')
sys.exit(0 if all(checks) else 1)
