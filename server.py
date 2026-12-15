import base64
import hashlib
import hmac
import json
import os
import secrets
import sqlite3
import threading
import time
from contextlib import closing
from http import HTTPStatus
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ROOT = Path(__file__).resolve().parent
DB = os.getenv("SQUAD_DB", str(ROOT / "squad.sqlite"))
lock = threading.Lock()
calls = {}
signals = {}
rings = {}
declined = {}
typists = {}
login_attempts = []
presence = {}

def initialize():
    with closing(sqlite3.connect(DB)) as db:
        db.executescript("""
        CREATE TABLE IF NOT EXISTS recent_registrations(created INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS users(id INTEGER PRIMARY KEY,name TEXT,token TEXT UNIQUE);
        CREATE TABLE IF NOT EXISTS spaces(id INTEGER PRIMARY KEY,name TEXT,owner INTEGER,invite TEXT UNIQUE);
        CREATE TABLE IF NOT EXISTS members(uid INTEGER,sid INTEGER,PRIMARY KEY(uid,sid));
        CREATE TABLE IF NOT EXISTS rooms(id INTEGER PRIMARY KEY,sid INTEGER,name TEXT,kind TEXT);
        CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY,rid INTEGER,uid INTEGER,body TEXT,stamp INTEGER);
        CREATE TABLE IF NOT EXISTS attachments(mid INTEGER PRIMARY KEY,name TEXT NOT NULL,bytes INTEGER NOT NULL,content BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS accounts(uid INTEGER PRIMARY KEY,login TEXT UNIQUE,salt BLOB,verifier BLOB);
        CREATE TABLE IF NOT EXISTS sessions(token TEXT PRIMARY KEY,uid INTEGER);
        CREATE TABLE IF NOT EXISTS reactions(mid INTEGER,uid INTEGER,PRIMARY KEY(mid,uid));
        CREATE TABLE IF NOT EXISTS replies(mid INTEGER PRIMARY KEY,parent INTEGER);
        CREATE TABLE IF NOT EXISTS bios(uid INTEGER PRIMARY KEY,bio TEXT,status TEXT,private INTEGER DEFAULT 0);
        CREATE TABLE IF NOT EXISTS profiles(uid INTEGER PRIMARY KEY,avatar TEXT,frame TEXT);
        CREATE TABLE IF NOT EXISTS friends(sender INTEGER,recipient INTEGER,accepted INTEGER DEFAULT 0,PRIMARY KEY(sender,recipient));
        CREATE TABLE IF NOT EXISTS direct_files(mid INTEGER PRIMARY KEY,name TEXT,bytes INTEGER,content BLOB);
        CREATE TABLE IF NOT EXISTS direct_meta(mid INTEGER PRIMARY KEY,parent INTEGER);
        CREATE TABLE IF NOT EXISTS direct_likes(mid INTEGER,uid INTEGER,PRIMARY KEY(mid,uid));
        CREATE TABLE IF NOT EXISTS direct_read(uid INTEGER,peer INTEGER,mid INTEGER,PRIMARY KEY(uid,peer));
        CREATE INDEX IF NOT EXISTS users_by_token ON users(token);
        CREATE TABLE IF NOT EXISTS direct(id INTEGER PRIMARY KEY,sender INTEGER,recipient INTEGER,body TEXT,stamp INTEGER);
        CREATE INDEX IF NOT EXISTS direct_pair ON direct(sender,recipient,id);
        CREATE INDEX IF NOT EXISTS chat ON messages(rid,id);
        """)

def check(condition, message):
    if not condition:
        raise ValueError(message)

def field(data, key, limit):
    value = data.get(key)
    check(isinstance(value,str) and 0 < len(value.strip()) <= limit, "Проверьте поле " + key)
    return value.strip()

def read_upload(db,data):
    name=field(data,"name",200)
    raw=base64.b64decode(field(data,"content",11200000),validate=True)
    check(0 < len(raw) <= 8*1024*1024,"Доступны файлы от 1 байта до 8 МиБ")
    used=db.execute("SELECT (SELECT COALESCE(SUM(bytes),0) FROM attachments)+(SELECT COALESCE(SUM(bytes),0) FROM direct_files)").fetchone()[0]
    check(used+len(raw)<=512*1024*1024,"Хранилище вложений заполнено")
    return name,raw

def end_ring(key):
    ring=rings.pop(key,None)
    if ring:
        for who in ring["pair"]:
            if calls.get(who,{}).get("sid")==key:
                calls.pop(who,None)
                signals.pop(who,None)

def call_control(db,action,data,uid):
    now=time.monotonic()
    for key,ring in list(rings.items()):
        if min(ring["seen"].values()) < now-(30 if ring["accepted"] else 45):
            end_ring(key)
    key=next((k for k,r in rings.items() if uid in r["pair"]),None)
    if action=="dial":
        peer=data.get("peer")
        check(isinstance(peer,int) and peer!=uid,"Выберите друга")
        check(db.execute("SELECT 1 FROM friends WHERE accepted=1 AND ((sender=? AND recipient=?) OR (sender=? AND recipient=?))",(uid,peer,peer,uid)).fetchone(),"Звонки доступны друзьям")
        check(key is None and not any(peer in r["pair"] for r in rings.values()),"Линия занята")
        key=-secrets.randbelow(2**50)-1
        rings[key]={"pair":(uid,peer),"seen":{uid:now,peer:now},"accepted":False}
    if key is None:return {}
    ring=rings[key]
    if action in ("answer","hangup"):
        check(data.get("key")==key,"Вызов уже завершён")
        if action=="hangup":
            if not ring["accepted"] and uid==ring["pair"][1]:declined[ring["pair"][0]]=key
            end_ring(key)
            return {}
        check(uid==ring["pair"][1],"Вызов принимает собеседник")
        ring["accepted"]=True
    if ring["accepted"]:ring["seen"][uid]=now
    peer=next(p for p in ring["pair"] if p!=uid)
    return dict(key=key,name=db.execute("SELECT name FROM users WHERE id=?",(peer,)).fetchone()[0],incoming=uid==ring["pair"][1],accepted=ring["accepted"])

def dispatch(db, action, data, token):
    if action in ("register", "register_account"):
        name = field(data,"name",40)
        credentials = None
        if action == "register_account":
            login = field(data,"login",64).casefold()
            password = field(data,"password",256)
            check(len(password)>=12,"Пароль должен содержать минимум 12 символов")
            check(not db.execute("SELECT 1 FROM accounts WHERE login=?",(login,)).fetchone(),"Логин занят")
            credentials = login, password
        if data.get("invite"):
            invite = field(data,"invite",128)
            legacy = os.getenv("SQUAD_ACCESS","")
            allowed = secrets.compare_digest(invite.encode(),legacy.encode()) or db.execute(
                "SELECT 1 FROM spaces WHERE invite=?", (invite,)
            ).fetchone()
            check(allowed, "Приглашение не найдено. Можно продолжить только с ником.")
        now = int(time.time())
        db.execute("DELETE FROM recent_registrations WHERE created <= ?", (now-60,))
        check(db.execute("SELECT count(*) FROM recent_registrations").fetchone()[0] < 30,
              "Много новых регистраций. Попробуй через минуту.")
        db.execute("INSERT INTO recent_registrations VALUES(?)", (now,))
        key = secrets.token_urlsafe(32)
        created = db.execute("INSERT INTO users(name,token) VALUES(?,?)",(name,key))
        if credentials:
            login, password = credentials
            salt = secrets.token_bytes(16)
            db.execute("INSERT INTO accounts VALUES(?,?,?,?)",(created.lastrowid,login,salt,
                hashlib.scrypt(password.encode(),salt=salt,n=16384,r=8,p=1)))
        return {"token":key}
    if action=="login":
        login=field(data,"login",64).casefold();password=field(data,"password",256)
        now=time.monotonic()
        login_attempts[:]=[(t,k) for t,k in login_attempts if t>now-60]
        check(len(login_attempts)<120 and sum(k==login for _,k in login_attempts)<8,"Слишком много попыток. Попробуйте через минуту.")
        login_attempts.append((now,login))
        account=db.execute("SELECT * FROM accounts WHERE login=?",(login,)).fetchone()
        salt=account["salt"] if account else bytes(16)
        digest=hashlib.scrypt(password.encode(),salt=salt,n=16384,r=8,p=1)
        check(account and hmac.compare_digest(account["verifier"],digest),"Неверный логин или пароль")
        login_attempts[:]=[(t,k) for t,k in login_attempts if k!=login]
        key=secrets.token_urlsafe(32)
        db.execute("INSERT INTO sessions VALUES(?,?)",(key,account["uid"]))
        return {"token":key}
    user = db.execute("SELECT id,name FROM users WHERE token=? OR id=(SELECT uid FROM sessions WHERE token=?)",(token,token)).fetchone()
    if not user:
        raise PermissionError("Войдите заново")
    uid = user["id"]
    if action=="bind_login":
        login=field(data,"login",64).casefold();password=field(data,"password",256)
        check(len(password)>=12,"Пароль должен содержать минимум 12 символов")
        check(not db.execute("SELECT 1 FROM accounts WHERE login=? OR uid=?",(login,uid)).fetchone(),"Логин занят или аккаунт уже привязан")
        salt=secrets.token_bytes(16)
        db.execute("INSERT INTO accounts VALUES(?,?,?,?)",(uid,login,salt,hashlib.scrypt(password.encode(),salt=salt,n=16384,r=8,p=1)))
        return {}
    if action=="logout":
        check(db.execute("SELECT 1 FROM accounts WHERE uid=?",(uid,)).fetchone(),"Сначала настройте вход по паролю")
        db.execute("DELETE FROM sessions WHERE token=?",(token,))
        db.execute("UPDATE users SET token=? WHERE id=? AND token=?",(secrets.token_urlsafe(32),uid,token))
        return {}
    if action=="ring":
        now=time.monotonic()
        for who,last in list(presence.items()):
            if last<now-18:presence.pop(who,None)
        presence[uid]=now
    if action in ("dial","ring","answer","hangup"):
        result=call_control(db,action,data,uid)
        if action=="ring":
            unread=db.execute("SELECT COUNT(*),MAX(d.id) FROM direct d LEFT JOIN direct_read r ON r.uid=? AND r.peer=d.sender JOIN friends f ON f.accepted=1 AND ((f.sender=d.sender AND f.recipient=d.recipient) OR (f.recipient=d.sender AND f.sender=d.recipient)) WHERE d.recipient=? AND d.id>COALESCE(r.mid,0)",(uid,uid)).fetchone()
            result.update(unread=unread[0],latest=unread[1],declined=declined.pop(uid,None),requests=[row[0] for row in db.execute("SELECT sender FROM friends WHERE recipient=? AND accepted=0",(uid,))])
        return result
    if action=="account":
        name=field(data,"name",40)
        bio=data.get("bio","");status=data.get("status")
        check(isinstance(bio,str) and len(bio)<=160 and status in ("В сети","Отошёл","Не беспокоить","Невидимый"),"Проверьте профиль")
        db.execute("UPDATE users SET name=? WHERE id=?",(name,uid))
        db.execute("INSERT OR REPLACE INTO bios VALUES(?,?,?,?)",(uid,bio,status,int(data.get("private") is True)))
        if uid in calls:calls[uid]["name"]=name
        return {}
    if action=="profile":
        avatar,frame=(data.get(key,"") for key in ("avatar","frame"))
        check(all(isinstance(x,str) and len(x)<=48 and all(ch in "abcdefghijklmnopqrstuvwxyz0123456789-" for ch in x) for x in (avatar,frame)),"Некорректное оформление")
        db.execute("INSERT OR REPLACE INTO profiles(uid,avatar,frame) VALUES(?,?,?)",(uid,avatar,frame))
        if uid in calls:calls[uid].update(avatar=avatar,frame=frame)
        return {}
    profile=db.execute("SELECT avatar,frame FROM profiles WHERE uid=?",(uid,)).fetchone()
    style=dict(profile) if profile else {}
    if action == "contacts":
        rows=db.execute("""SELECT DISTINCT u.id,u.name FROM users u JOIN members other ON other.uid=u.id
                           JOIN members mine ON mine.sid=other.sid WHERE mine.uid=? AND u.id<>?
                           UNION SELECT u.id,u.name FROM users u JOIN friends f ON
                           (f.sender=? AND f.recipient=u.id) OR (f.recipient=? AND f.sender=u.id) ORDER BY name""",(uid,uid,uid,uid))
        links={r["other"]:("friend" if r["accepted"] else "sent" if r["sender"]==uid else "received")
               for r in db.execute("SELECT *,CASE WHEN sender=? THEN recipient ELSE sender END AS other FROM friends WHERE sender=? OR recipient=?",(uid,uid,uid))}
        return {"people":[dict(id=r["id"],name=r["name"],status=links.get(r["id"],"new")) for r in rows]}
    if action in ("friend","unfriend","direct","direct_send","direct_upload","direct_download","direct_react"):
        peer=data.get("peer")
        check(isinstance(peer,int) and peer!=uid,"Выберите собеседника")
        link=db.execute("SELECT * FROM friends WHERE (sender=? AND recipient=?) OR (sender=? AND recipient=?)",(uid,peer,peer,uid)).fetchone()
        if action=="friend":
            if link:
                if link["recipient"]==uid:db.execute("UPDATE friends SET accepted=1 WHERE sender=? AND recipient=?",(peer,uid))
            else:
                check(db.execute("SELECT 1 FROM members a JOIN members b ON a.sid=b.sid WHERE a.uid=? AND b.uid=?",(uid,peer)).fetchone(),"Нужен общий сервер")
                db.execute("INSERT INTO friends(sender,recipient) VALUES(?,?)",(uid,peer))
            return {}
        if action=="unfriend":
            for k,r in list(rings.items()):
                if set(r["pair"])=={uid,peer}:end_ring(k)
            db.execute("DELETE FROM friends WHERE (sender=? AND recipient=?) OR (sender=? AND recipient=?)",(uid,peer,peer,uid))
            return {}
        check(link and link["accepted"],"Доступно после принятия заявки")
        pair="((sender=? AND recipient=?) OR (sender=? AND recipient=?))"
        participants=(uid,peer,peer,uid)
        if action in ("direct_react","direct_download"):
            mid=data.get("mid")
            check(db.execute("SELECT 1 FROM direct WHERE id=? AND "+pair,(mid,*participants)).fetchone(),"Сообщение недоступно")
            if action=="direct_download":
                item=db.execute("SELECT content FROM direct_files WHERE mid=?",(mid,)).fetchone()
                check(item,"Файл не найден")
                return {"content":base64.b64encode(item["content"]).decode("ascii")}
            if data.get("on") is True:db.execute("INSERT OR IGNORE INTO direct_likes VALUES(?,?)",(mid,uid))
            else:db.execute("DELETE FROM direct_likes WHERE mid=? AND uid=?",(mid,uid))
            return {}
        if action in ("direct_send","direct_upload"):
            parent=data.get("reply")
            if parent is not None:check(db.execute("SELECT 1 FROM direct WHERE id=? AND "+pair,(parent,*participants)).fetchone(),"Сообщение недоступно")
            if action=="direct_upload":
                name,raw=read_upload(db,data)
                body="Файл: "+name
            else:body=field(data,"text",2000)
            mid=db.execute("INSERT INTO direct(sender,recipient,body,stamp) VALUES(?,?,?,?)",(uid,peer,body,int(time.time()))).lastrowid
            if action=="direct_upload":db.execute("INSERT INTO direct_files VALUES(?,?,?,?)",(mid,name,len(raw),raw))
            if parent is not None:db.execute("INSERT INTO direct_meta VALUES(?,?)",(mid,parent))
            return {}
        rows=db.execute("""SELECT d.id,d.sender AS uid,u.name,d.body,d.stamp,a.name AS filename,a.bytes,
                           (SELECT count(*) FROM direct_likes WHERE mid=d.id) AS likes,EXISTS(SELECT 1 FROM direct_likes WHERE uid=? AND mid=d.id) AS liked,
                           (SELECT substr(src.body,1,100) FROM direct_meta JOIN direct src ON src.id=direct_meta.parent WHERE mid=d.id) AS quote
                           FROM direct d JOIN users u ON u.id=d.sender LEFT JOIN direct_files a ON a.mid=d.id WHERE """+pair+" ORDER BY d.id DESC LIMIT 100",(uid,*participants))
        messages=list(map(dict,rows))[::-1]
        if messages:db.execute("INSERT OR REPLACE INTO direct_read VALUES(?,?,?)",(uid,peer,messages[-1]["id"]))
        return {"messages":messages}
    if action == "spaces":
        rows = db.execute("SELECT s.id,s.name FROM spaces s JOIN members m ON s.id=m.sid WHERE m.uid=? ORDER BY s.id",(uid,))
        bio=db.execute("SELECT bio,status,private FROM bios WHERE uid=?",(uid,)).fetchone()
        return {"user":{**dict(user),"bound":bool(db.execute("SELECT 1 FROM accounts WHERE uid=?",(uid,)).fetchone()),**style,**(dict(bio) if bio else {})},"spaces":list(map(dict,rows))}
    if action == "create":
        sid = db.execute("INSERT INTO spaces(name,owner,invite) VALUES(?,?,?)",(field(data,"name",50),uid,secrets.token_urlsafe(16))).lastrowid
        db.execute("INSERT INTO members VALUES(?,?)",(uid,sid))
        db.executemany("INSERT INTO rooms(sid,name,kind) VALUES(?,?,?)",[(sid,"общий","text"),(sid,"Игровая","voice")])
        return {"id":sid}
    if action == "join":
        row = db.execute("SELECT id FROM spaces WHERE invite=?",(field(data,"invite",80),)).fetchone()
        check(row,"Приглашение не найдено")
        db.execute("INSERT OR IGNORE INTO members VALUES(?,?)",(uid,row["id"]))
        return dict(row)
    sid = data.get("sid")
    if isinstance(sid,int) and sid<0:
        ring=rings.get(sid)
        check(ring and uid in ring["pair"] and ring["accepted"] and action in ("state","voice","signal"),"Вызов завершён")
        space={"name":"Личный звонок","owner":None}
        rooms=[{"id":sid,"name":"Личный звонок","kind":"voice"}]
    else:
        space = db.execute("SELECT s.* FROM spaces s JOIN members m ON s.id=m.sid WHERE m.uid=? AND s.id=?",(uid,sid)).fetchone()
        check(space,"Нет доступа к серверу")
        rooms = list(map(dict,db.execute("SELECT * FROM rooms WHERE sid=? ORDER BY id",(sid,))))
    def room(rid, kind):
        return any(r["id"] == rid and r["kind"] == kind for r in rooms)
    if action=="members":
        rows=db.execute("""SELECT u.id,u.name,p.avatar,p.frame,b.bio,b.status,b.private,EXISTS(SELECT 1 FROM friends f WHERE f.accepted=1 AND ((f.sender=u.id AND f.recipient=?) OR (f.recipient=u.id AND f.sender=?))) AS friend
                          FROM members m JOIN users u ON u.id=m.uid LEFT JOIN profiles p ON p.uid=m.uid LEFT JOIN bios b ON b.uid=m.uid WHERE m.sid=? ORDER BY u.name""",(uid,uid,sid))
        people=[]
        for row in rows:
            person=dict(row)
            if person.pop("private") and not(person["friend"] or person["id"]==uid):person.update(bio="",status=None)
            person["online"]=uid==person["id"] or (person["id"] in presence and person["status"]!="Невидимый")
            if person["status"]=="Невидимый" and person["id"]!=uid:person["status"]=None
            people.append(person)
        return {"people":people,"bytes":db.execute("SELECT COALESCE(SUM(a.bytes),0) FROM attachments a JOIN messages m ON m.id=a.mid JOIN rooms r ON r.id=m.rid WHERE r.sid=?",(sid,)).fetchone()[0]}
    if action=="around":
        mid=data.get("mid")
        check(room(data.get("rid"),"text") and db.execute("SELECT 1 FROM messages WHERE rid=? AND id=?",(data["rid"],mid)).fetchone(),"Сообщение недоступно")
        rows=db.execute("SELECT m.id,u.name,m.body FROM messages m JOIN users u ON u.id=m.uid WHERE m.rid=? AND m.id<=? ORDER BY m.id DESC LIMIT 15",(data["rid"],mid))
        return {"messages":list(map(dict,rows))[::-1]}
    if action=="search":
        query=field(data,"query",160).casefold()
        db.create_function("fold",1,str.casefold)
        rows=db.execute("""SELECT m.id,m.rid,r.name AS channel,u.name,m.body FROM messages m
                           JOIN rooms r ON r.id=m.rid JOIN users u ON u.id=m.uid
                           WHERE r.sid=? AND instr(fold(m.body),?)>0 ORDER BY m.id DESC LIMIT 50""",(sid,query))
        return {"messages":list(map(dict,rows))}
    if action == "invite":
        return {"invite":space["invite"]}
    if action in ("rename_space","rename_room","rotate_invite"):
        check(space["owner"] == uid,"Настройки доступны владельцу")
        if action == "rename_space":
            db.execute("UPDATE spaces SET name=? WHERE id=?", (field(data,"name",50),sid))
        elif action == "rename_room":
            cur=db.execute("UPDATE rooms SET name=? WHERE id=? AND sid=?", (field(data,"name",50),data.get("rid"),sid))
            check(cur.rowcount,"Канал не найден")
        else:
            db.execute("UPDATE spaces SET invite=? WHERE id=?", (secrets.token_urlsafe(16),sid))
        return {}
    if action == "room":
        check(space["owner"] == uid,"Каналы добавляет владелец")
        kind = data.get("kind")
        check(kind in ("voice","text"),"Выберите тип канала")
        db.execute("INSERT INTO rooms(sid,name,kind) VALUES(?,?,?)",(sid,field(data,"name",50),kind))
        return {}
    rid = data.get("rid")
    now = time.monotonic()
    for old, call in list(calls.items()):
        if now-call["seen"] > 25:
            del calls[old]
            signals.pop(old,None)
    def same(peer):
        return uid in calls and peer in calls and calls[uid]["rid"] == calls[peer]["rid"] and calls[uid]["sid"] == sid
    if action == "voice":
        if rid is None or room(rid,"voice"):
            calls.pop(uid,None)
            signals.pop(uid,None)
            if rid is not None:
                calls[uid] = dict(**style,id=uid,name=user["name"],sid=sid,rid=rid,seen=now,session=secrets.token_hex(8))
            ice = json.loads(os.getenv("SQUAD_ICE",'[{"urls":"stun:stun.l.google.com:19302"}]'))
            secret = os.getenv("SQUAD_TURN_SECRET")
            if secret and rid is not None:
                username = f"{int(time.time()) + 21600}:{uid}"
                credential = base64.b64encode(hmac.digest(secret.encode(),username.encode(),"sha1")).decode()
                ice.append({"urls":os.environ["SQUAD_TURN_URLS"].split(","),"username":username,"credential":credential})
            return {"iceServers":ice}
        raise ValueError("Нет такого голосового канала")
    if action == "signal":
        peer = data.get("peer")
        check(same(peer) and calls[peer]["session"] == data.get("target") and calls[uid]["session"] == data.get("source"),"Участник отключился")
        queue = signals.setdefault(peer,[])
        check(len(queue)<1024 and sum(item["peer"]==uid for item in queue)<128,"Очередь соединения заполнена")
        queue.append(dict(peer=uid,source=calls[uid]["session"],payload=data["payload"]))
        return {}
    if action == "upload":
        check(room(rid,"text"),"Нет такого чата")
        name,raw=read_upload(db,data)
        mid=db.execute("INSERT INTO messages(rid,uid,body,stamp) VALUES(?,?,?,?)",(rid,uid,"Файл: "+name,int(time.time()))).lastrowid
        db.execute("INSERT INTO attachments VALUES(?,?,?,?)",(mid,name,len(raw),raw))
        return {}
    if action == "download":
        check(room(rid,"text"),"Нет доступа к чату")
        item=db.execute("SELECT a.content FROM attachments a JOIN messages m ON m.id=a.mid WHERE mid=? AND m.rid=?",(data.get("mid"),rid)).fetchone()
        check(item,"Файл не найден")
        return {"content":base64.b64encode(item["content"]).decode("ascii")}
    if action=="typing":
        check(room(rid,"text"),"Нет такого чата")
        typists[uid]=(rid,user["name"],now)
        return {}
    if action=="delete_message":
        mid=data.get("mid")
        check(room(rid,"text") and db.execute("SELECT 1 FROM messages WHERE rid=? AND uid=? AND id=?",(rid,uid,mid)).fetchone(),"Удалять можно только свои сообщения")
        db.execute("DELETE FROM attachments WHERE mid=?",(mid,))
        db.execute("DELETE FROM replies WHERE mid=? OR parent=?",(mid,mid))
        db.execute("DELETE FROM reactions WHERE mid=?",(mid,))
        db.execute("DELETE FROM messages WHERE id=?",(mid,))
        return {}
    if action=="react":
        mid=data.get("mid")
        check(room(rid,"text") and db.execute("SELECT 1 FROM messages WHERE rid=? AND id=?",(rid,mid)).fetchone(),"Нет сообщения")
        if data.get("on") is True:db.execute("INSERT OR IGNORE INTO reactions VALUES(?,?)",(mid,uid))
        else:db.execute("DELETE FROM reactions WHERE mid=? AND uid=?",(mid,uid))
        return {}
    if action == "send":
        check(room(rid,"text"),"Нет такого чата")
        parent=data.get("reply")
        if parent is not None:check(db.execute("SELECT 1 FROM messages WHERE id=? AND rid=?",(parent,rid)).fetchone(),"Исходное сообщение недоступно")
        mid=db.execute("INSERT INTO messages(rid,uid,body,stamp) VALUES(?,?,?,?)",(rid,uid,field(data,"text",2000),int(time.time()))).lastrowid
        if parent is not None:db.execute("INSERT INTO replies VALUES(?,?)",(mid,parent))
        typists.pop(uid,None)
        return {}
    check(action=="state","Неизвестная команда")
    if uid in calls and calls[uid]["sid"] == sid:
        calls[uid]["seen"] = now
    messages = []
    if room(rid,"text"):
        messages = list(map(dict,db.execute("""SELECT m.id,m.uid,(SELECT count(*) FROM reactions WHERE mid=m.id) AS likes,EXISTS(SELECT 1 FROM reactions WHERE mid=m.id AND uid=?) AS liked,(SELECT substr(original.body,1,100) FROM replies JOIN messages original ON original.id=replies.parent WHERE mid=m.id) AS quote,u.name,p.avatar,p.frame,m.body,m.stamp,a.name AS filename,a.bytes FROM messages m JOIN users u ON u.id=m.uid LEFT JOIN profiles p ON p.uid=m.uid LEFT JOIN attachments a ON a.mid=m.id WHERE rid=? ORDER BY m.id DESC LIMIT 100""",(uid,rid))))[::-1]
    for who,(_,_,stamp) in list(typists.items()):
        if now-stamp>4:typists.pop(who,None)
    return dict(typing=[name for who,(room_id,name,_) in typists.items() if who!=uid and rid==room_id and room(rid,"text")],spaceName=space["name"],rooms=rooms,owner=space["owner"],messages=messages,people=[{k:v for k,v in c.items() if k!="seen"} for c in calls.values() if c["sid"]==sid],signals=signals.pop(uid,[]) if uid in calls and calls[uid]["sid"]==sid else [])

class Handler(SimpleHTTPRequestHandler):
    def __init__(self,*args,**kw):
        super().__init__(*args,directory=str(ROOT/"public"),**kw)
    def do_POST(self):
        try:
            check(self.path.startswith("/api/"),"Неизвестный адрес")
            size = int(self.headers.get("Content-Length","0"))
            limit=11210000 if self.path in ("/api/upload","/api/direct_upload") else 65536
            check(0<size<=limit,"Размер запроса")
            data = json.loads(self.rfile.read(size))
            check(isinstance(data,dict),"Нужен объект")
            with lock, closing(sqlite3.connect(DB)) as db, db:
                db.row_factory = sqlite3.Row
                result = dispatch(db,self.path[5:],data,self.headers.get("Authorization","").removeprefix("Bearer "))
            status = 200
        except (KeyError,ValueError,TypeError,sqlite3.InterfaceError,sqlite3.ProgrammingError,PermissionError) as e:
            status = 401 if isinstance(e,PermissionError) else 400
            result = {"error":str(e)}
        body = json.dumps(result,ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type","application/json; charset=utf-8")
        self.send_header("Cache-Control","no-store")
        self.send_header("Content-Length",str(len(body)))
        self.end_headers()
        self.wfile.write(body)
    def list_directory(self,path):
        self.send_error(HTTPStatus.NOT_FOUND)
    def log_message(self,fmt,*args):
        if self.command != "POST":
            super().log_message(fmt,*args)

class RadioServer(ThreadingHTTPServer):
    request_queue_size = 64

if __name__ == "__main__":
    initialize()
    server = RadioServer((os.getenv("SQUAD_HOST","127.0.0.1"),int(os.getenv("SQUAD_PORT","8765"))),Handler)
    print("Squad Radio http://%s:%s" % server.server_address,flush=True)
    server.serve_forever()
