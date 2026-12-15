"""Structural/resource checks; never reports C# execution or Windows UI as passed."""
from pathlib import Path
import xml.etree.ElementTree as ET, zipfile, re, io, csv, hashlib, sys
from PIL import Image
r=Path(__file__).resolve().parents[1]; checks=[]
def check(n,ok):
 checks.append(bool(ok)); print(('PASS ' if ok else 'FAIL ')+n)
for p in [r/'Alo.Setup/Alo.Setup.csproj',r/'Alo.Setup.Core/Alo.Setup.Core.csproj',r/'Alo.Setup.Tests/Alo.Setup.Tests.csproj',r/'Alo.Setup/app.manifest']:
 try: ET.parse(p);check('XML '+p.name,True)
 except ET.ParseError:check('XML '+p.name,False)
sol=(r/'Alo.Native.sln').read_text(encoding='utf-8-sig'); projects=re.findall(r'Project\("[^"]+"\) = "[^"]+", "([^"]+)", "([^"]+)"',sol)
check('five solution projects resolve',len(projects)==5 and all((r/p.replace('\\','/')).exists() for p,g in projects))
check('each project has x64 build mappings',all(all(f'{g}.{cfg}|x64.{k}' in sol for cfg in ['Debug','Release'] for k in ['ActiveCfg','Build.0']) for p,g in projects))
proj=(r/'Alo.Setup/Alo.Setup.csproj').read_text(encoding='utf-8-sig'); core=(r/'Alo.Setup.Core/PayloadInstaller.cs').read_text(encoding='utf-8-sig'); form=(r/'Alo.Setup/SetupForm.cs').read_text(encoding='utf-8-sig'); links=(r/'Alo.Setup/ShortcutWriter.cs').read_text(encoding='utf-8-sig'); build=(r/'build.ps1').read_text(encoding='utf-8-sig'); test=(r/'test.ps1').read_text(encoding='utf-8-sig'); tc=(r/'Alo.Setup.Tests/Program.cs').read_text(encoding='utf-8-sig')
check('native setup and original WinUI client','<UseWindowsForms>true' in proj and '<UseWinUI>true' in (r/'Alo.Client/Alo.Client.csproj').read_text(encoding='utf-8-sig'))
check('setup and tests reference same installer core',all('Alo.Setup.Core.csproj' in (r/f'{p}/{p}.csproj').read_text(encoding='utf-8-sig') for p in ['Alo.Setup','Alo.Setup.Tests']))
check('embedded resource names match runtime',all(v in proj and v in form for v in ['Alo.Setup.Payload.zip','Alo.Setup.Payload.sha256','Alo.Setup.Logo.png']))
def build_order(script):
    steps = (
        ('client publication', r'^\s*dotnet publish \.\\Alo\.Client\\Alo\.Client\.csproj\b'),
        ('client ZIP creation', r'^\s*\[System\.IO\.Compression\.ZipFile\]::CreateFromDirectory\(\$client,\s*\$payload,'),
        ('client ZIP SHA-256', r'^\s*\(Get-FileHash -Algorithm SHA256 \$payload\)\.Hash\s*\|\s*Set-Content\b[^\r\n]*\s\$hash\s*$'),
        ('installer publication', r'^\s*dotnet publish \.\\Alo\.Setup\\Alo\.Setup\.csproj\b'),
    )
    commands = [(name, re.search(pattern, script, re.MULTILINE)) for name, pattern in steps]
    missing = [name for name, match in commands if match is None]
    if missing:
        return False, 'missing ' + ', '.join(missing), ''
    positions = [match.start() for _, match in commands]
    setup_command = script[positions[-1]:].lstrip().splitlines()[0]
    if positions != sorted(positions):
        return False, 'expected client publication → ZIP → SHA-256 → installer publication', setup_command
    return True, '', setup_command

in_order, reason, setup_command = build_order(build)
check('build publishes client, creates ZIP, hashes it and publishes setup' + (': ' + reason if reason else ''), in_order)
check('setup publication receives the same ZIP and hash', all(v in setup_command for v in [
    'PayloadPath=$payload', 'PayloadHashPath=$hash', 'PublishSingleFile=true', '--self-contained true'
]))
check('test script invokes both actual runners',all(v in test for v in ['Alo.Core.Tests.csproj','Alo.Setup.Tests.csproj','LASTEXITCODE']))
check('client version pin preserved','1.8.260921001' in (r/'Alo.Client/Alo.Client.csproj').read_text(encoding='utf-8-sig'))
check('current-user installation manifest','level="asInvoker"' in (r/'Alo.Setup/app.manifest').read_text(encoding='utf-8-sig'))
deployment=(r/'Alo.Setup/Deployment.cs').read_text(encoding='utf-8-sig')
check('five wizard states wired',all(f'case {i}:' in form for i in range(5)) and all(v in form for v in ['PayloadInstaller.Install','deployment.Activate','Process.Start','OperationCanceledException']) and 'ShortcutWriter.Create' in deployment)
check('hash before destination creation',core.index('SHA256.HashData(payload)')<core.index('var root = PrepareRoot(requestedRoot)'))
check('staging and nonoverwriting file creation',all(v in core for v in ['FileMode.CreateNew','Directory.Move(staging, final)','OrdinalIgnoreCase','FileAttributes.ReparsePoint','ValidateRelative','OwnerFile']))
check('shortcut names and both Windows locations',all(v in links for v in ['Alo.lnk','SpecialFolder.Programs','SpecialFolder.DesktopDirectory','IconLocation','WorkingDirectory','IsManagedTarget']))
check('rollback logic for already committed links','committed.AsEnumerable().Reverse()' in links)
check('functional test case source count',len(re.findall(r'\bCheck\("',tc))==11 and len(re.findall(r'"[^"]+"',re.search(r'foreach\(var bad in new\[\]\{(.*?)\}\)',tc).group(1)))==12) # 10 fixed cases + 12 parameter cases; includes Check("reject ") call once
with zipfile.ZipFile(r/'References/Alo-Master-Kit.zip') as m:
 d=next(n for n in m.namelist() if n.endswith('/Alo-Desktop-Kit.zip'))
 with zipfile.ZipFile(io.BytesIO(m.read(d))) as z:
  for name in ['app.ico','app-256.png']:
   check('original Desktop Kit bytes '+name,(r/'Alo.Setup/Assets'/name).read_bytes()==z.read('alo-desktop-kit/icons/'+name))
with Image.open(r/'Alo.Setup/Assets/app.ico') as im:check('ICO sizes 16–256', {(16,16),(256,256)}<=im.ico.sizes())
check('no web rendering in installer','WebView2' not in form+proj and 'Electron' not in form+proj)
check('final handoff and acceptance present',all((r/p).is_file() for p in ['FINAL-PROMPT.md','Docs/Final-Windows-checklist.md','Docs/Stage5.md']))
check('20% retained','EventVolume {get;init;} =20;' in (r/'Alo.Client/Models/SettingsState.cs').read_text(encoding='utf-8-sig').replace('= 20','=20') or bool(re.search(r'EventVolume\s*\{get;init;\}\s*=20;', (r/'Alo.Client/Models/SettingsState.cs').read_text(encoding='utf-8-sig'))))
print(f'RESULT {sum(checks)}/{len(checks)} structural checks passed')
print('NOT EXECUTED: C# tests, compilation, actual installation, shortcuts, launch, DPI.')
sys.exit(0 if all(checks) else 1)
