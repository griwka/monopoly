import base64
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
        CREATE TABLE IF NOT EXISTS profiles(uid INTEGER PRIMARY KEY,avatar TEXT,frame TEXT);
        CREATE TABLE IF NOT EXISTS friends(sender INTEGER,recipient INTEGER,accepted INTEGER DEFAULT 0,PRIMARY KEY(sender,recipient));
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

def dispatch(db, action, data, token):
    if action == "register":
        name = field(data,"name",40)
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
        db.execute("INSERT INTO users(name,token) VALUES(?,?)",(name,key))
        return {"token":key}
    user = db.execute("SELECT id,name FROM users WHERE token=?",(token,)).fetchone()
    if not user:
        raise PermissionError("Войдите заново")
    uid = user["id"]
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
    if action in ("friend","unfriend","direct","direct_send"):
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
            db.execute("DELETE FROM friends WHERE (sender=? AND recipient=?) OR (sender=? AND recipient=?)",(uid,peer,peer,uid))
            return {}
        check(link and link["accepted"],"Доступно после принятия заявки")
        if action=="direct_send":
            db.execute("INSERT INTO direct(sender,recipient,body,stamp) VALUES(?,?,?,?)",(uid,peer,field(data,"text",2000),int(time.time())))
            return {}
        rows=db.execute("SELECT d.id,u.name,d.body FROM direct d JOIN users u ON u.id=d.sender WHERE (sender=? AND recipient=?) OR (sender=? AND recipient=?) ORDER BY d.id DESC LIMIT 100",(uid,peer,peer,uid))
        return {"messages":list(map(dict,rows))[::-1]}
    if action == "spaces":
        rows = db.execute("SELECT s.id,s.name FROM spaces s JOIN members m ON s.id=m.sid WHERE m.uid=? ORDER BY s.id",(uid,))
        return {"user":{**dict(user),**style},"spaces":list(map(dict,rows))}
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
    space = db.execute("SELECT s.* FROM spaces s JOIN members m ON s.id=m.sid WHERE m.uid=? AND s.id=?",(uid,sid)).fetchone()
    check(space,"Нет доступа к серверу")
    rooms = list(map(dict,db.execute("SELECT * FROM rooms WHERE sid=? ORDER BY id",(sid,))))
    def room(rid, kind):
        return any(r["id"] == rid and r["kind"] == kind for r in rooms)
    if action=="search":
        query=field(data,"query",160)
        rows=db.execute("""SELECT m.id,m.rid,r.name AS channel,u.name,m.body FROM messages m
                           JOIN rooms r ON r.id=m.rid JOIN users u ON u.id=m.uid
                           WHERE r.sid=? AND instr(lower(m.body),lower(?))>0 ORDER BY m.id DESC LIMIT 50""",(sid,query))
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
        name=field(data,"name",200)
        raw=base64.b64decode(field(data,"content",11200000),validate=True)
        check(0 < len(raw) <= 8*1024*1024,"Доступны файлы от 1 байта до 8 МиБ")
        used=db.execute("SELECT COALESCE(SUM(bytes),0) FROM attachments").fetchone()[0]
        check(used+len(raw)<=512*1024*1024,"Хранилище вложений заполнено")
        mid=db.execute("INSERT INTO messages(rid,uid,body,stamp) VALUES(?,?,?,?)",(rid,uid,"Файл: "+name,int(time.time()))).lastrowid
        db.execute("INSERT INTO attachments VALUES(?,?,?,?)",(mid,name,len(raw),raw))
        return {}
    if action == "download":
        check(room(rid,"text"),"Нет доступа к чату")
        item=db.execute("SELECT a.content FROM attachments a JOIN messages m ON m.id=a.mid WHERE mid=? AND m.rid=?",(data.get("mid"),rid)).fetchone()
        check(item,"Файл не найден")
        return {"content":base64.b64encode(item["content"]).decode("ascii")}
    if action == "send":
        check(room(rid,"text"),"Нет такого чата")
        db.execute("INSERT INTO messages(rid,uid,body,stamp) VALUES(?,?,?,?)",(rid,uid,field(data,"text",2000),int(time.time())))
        return {}
    check(action=="state","Неизвестная команда")
    if uid in calls and calls[uid]["sid"] == sid:
        calls[uid]["seen"] = now
    messages = []
    if room(rid,"text"):
        messages = list(map(dict,db.execute("""SELECT m.id,u.name,p.avatar,p.frame,m.body,m.stamp,a.name AS filename,a.bytes FROM messages m JOIN users u ON u.id=m.uid LEFT JOIN profiles p ON p.uid=m.uid LEFT JOIN attachments a ON a.mid=m.id WHERE rid=? ORDER BY m.id DESC LIMIT 100""",(rid,))))[::-1]
    return dict(spaceName=space["name"],rooms=rooms,owner=space["owner"],messages=messages,people=[{k:v for k,v in c.items() if k!="seen"} for c in calls.values() if c["sid"]==sid],signals=signals.pop(uid,[]) if uid in calls and calls[uid]["sid"]==sid else [])

class Handler(SimpleHTTPRequestHandler):
    def __init__(self,*args,**kw):
        super().__init__(*args,directory=str(ROOT/"public"),**kw)
    def do_POST(self):
        try:
            check(self.path.startswith("/api/"),"Неизвестный адрес")
            size = int(self.headers.get("Content-Length","0"))
            limit=11210000 if self.path=="/api/upload" else 65536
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
