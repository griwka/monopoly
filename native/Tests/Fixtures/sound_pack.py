#!/usr/bin/env python3
"""Validate frozen Hybrid Final fixture, stage exact WAVs and updated manifest, or verify deployed folder.
No writes to source project; --stage requires an empty destination. Python stdlib only.
"""
import argparse, csv, hashlib, io, json, pathlib, wave, zipfile
HERE=pathlib.Path(__file__).resolve().parent
EXPECTED=json.loads((HERE/'soft-hybrid.sha256.json').read_text(encoding='utf-8'))

def check_bytes(name,data):
    if hashlib.sha256(data).hexdigest()!=EXPECTED[name]: raise ValueError(f'SHA mismatch: {name}')
    with wave.open(io.BytesIO(data),'rb') as w:
        if (w.getnchannels(),w.getsampwidth(),w.getframerate(),w.getcomptype())!=(1,2,48000,'NONE'): raise ValueError(f'PCM: {name}')
        count=w.getnframes(); raw=w.readframes(count)
        if count<=0 or len(raw)!=count*2: raise ValueError(f'Payload: {name}')
        return count/48000

def verify_folder(folder):
    files={p.name for p in folder.glob('*.wav')}
    if files!=set(EXPECTED): raise ValueError('WAV names mismatch')
    for name in sorted(files): check_bytes(name,(folder/name).read_bytes())
    m=json.loads((folder/'manifest.json').read_text(encoding='utf-8-sig'))
    items=m['sounds']; ids=[x['id']+'.wav' for x in items]
    if len(ids)!=len(EXPECTED) or set(ids)!=set(EXPECTED): raise ValueError('manifest IDs mismatch')
    print(f'PASS {len(files)}/{len(EXPECTED)} WAV + manifest IDs: {folder}')

def stage(archive,old_manifest,destination):
    if destination.exists() and any(destination.iterdir()): raise ValueError('Stage folder must be empty')
    m=json.loads(old_manifest.read_text(encoding='utf-8-sig'))
    ids=[x['id']+'.wav' for x in m['sounds']]
    if len(ids)!=28 or set(ids)!=set(EXPECTED): raise ValueError('Original manifest IDs differ')
    with zipfile.ZipFile(archive) as z:
        entries=[n for n in z.namelist() if n.lower().endswith('.wav')]
        if len(entries)!=28 or set(entries)!={'Assets/Sounds/'+n for n in EXPECTED}: raise ValueError('ZIP names differ')
        rows=list(csv.DictReader(io.StringIO(z.read('QA.csv').decode('utf-8-sig'))))
        if len(rows)!=28 or {r['id']+'.wav':r['sha256'] for r in rows}!=EXPECTED: raise ValueError('QA differs')
        data={name:z.read('Assets/Sounds/'+name) for name in EXPECTED}
        duration={name:check_bytes(name,b) for name,b in data.items()}
    m['name']='Alo Soft Hybrid Final'; m['version']='hybrid-final'
    for item in m['sounds']:
        name=item['id']+'.wav'; item['duration']=duration[name]; item['description']='Alo Soft Hybrid Final — '+item['name']; item['loop']=False
        # Native loader uses ID + .wav; keep original relative-path convention (manifest used by catalog).
        item['sha256']=EXPECTED[name]
        # Original OGG files are not part of Hybrid Final; don't advertise them as replacement audio.
        item.pop('ogg',None)
    m.pop('ogg_format',None)
    destination.mkdir(parents=True,exist_ok=True)
    for name,b in data.items(): (destination/name).write_bytes(b)
    (destination/'manifest.json').write_text(json.dumps(m,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    verify_folder(destination)

p=argparse.ArgumentParser(); sub=p.add_subparsers(dest='mode',required=True)
s=sub.add_parser('stage');s.add_argument('archive',type=pathlib.Path);s.add_argument('old_manifest',type=pathlib.Path);s.add_argument('destination',type=pathlib.Path)
v=sub.add_parser('verify');v.add_argument('folder',type=pathlib.Path)
a=p.parse_args()
if a.mode=='stage':stage(a.archive,a.old_manifest,a.destination)
else:verify_folder(a.folder)
