import os, subprocess, sys, tempfile, time, urllib.request, zipfile
from contextlib import ExitStack
from pathlib import Path
from playwright.sync_api import sync_playwright

def name(page, value):
    if not desktop_test:page.goto(url)
    page.locator("#value").fill(value)
    page.get_by_text("Продолжить",exact=True).click()
    page.locator("#profile").get_by_text(value).wait_for()

def submit(page, button, value):
    page.get_by_role("button",name=button,exact=True).click()
    page.locator("#value").fill(value)
    page.get_by_text("Продолжить",exact=True).click()
    page.locator("#dialog").wait_for(state="hidden")

def five_clients(browser,a,b,code):
    pages=[a,b]
    for i in range(3):
        pg=browser.new_page();name(pg,"Участник "+str(i));submit(pg,"По коду",code);pages.append(pg)
    for pg in pages:pg.get_by_role("button",name="◖ Игровая").click()
    for pg in pages:pg.wait_for_function("document.querySelectorAll('#media audio').length===8",timeout=30000)
    for pg in pages:
        pg.evaluate("""()=>{navigator.mediaDevices.getDisplayMedia=async()=>{const c=document.createElement('canvas');c.width=1280;c.height=720;window.fixtureCanvas=c;const x=c.getContext('2d');let n=0;setInterval(()=>{x.fillStyle=n++%2?'#224477':'#224488';x.fillRect(0,0,1280,720);},50);return c.captureStream(20);}}""")
        pg.locator("#share").click()
    for pg in pages:
        for i in range(4):
            pg.locator("#callPeople .watch").nth(i).click()
        pg.wait_for_function("document.querySelectorAll('.streamPlayer:not([hidden])').length===4")
    for i in range(6):
        time.sleep(2)
        result=[pg.evaluate("""()=>[document.querySelector('#notice').textContent,[...document.querySelectorAll('#media video')].map(v=>[v.videoWidth,v.getVideoPlaybackQuality().totalVideoFrames])]""") for pg in pages]

        if all(len(r)==4 and all(w and f>2 for w,f in r) for _,r in result):break
    else:raise RuntimeError(str(result))
    print('Five clients each received four simultaneous screen streams')
    return

url="http://127.0.0.1:18765"
desktop_test="--desktop" in sys.argv
with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as d, sync_playwright() as pw, ExitStack() as stack:
    server=subprocess.Popen(["python","server.py"],env={**os.environ,"SQUAD_DB":str(Path(d)/"test.db"),"SQUAD_PORT":"18765","SQUAD_ICE":"[]"},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        for _ in range(30):
            try: urllib.request.urlopen(url).close();break
            except OSError: time.sleep(.1)
        if desktop_test:
            from desktop.test_client import launch_client
            unpack=Path(d)/"unpacked"
            with zipfile.ZipFile("dist/Alo-Windows-x64.zip") as archive:archive.extractall(unpack)
            a=launch_client(pw,stack,Path("dist/Alo/Alo.exe"),Path(d)/"first",25081,url)
            b=launch_client(pw,stack,unpack/"Alo.exe",Path(d)/"second",25082,url)
        else:
            browser=pw.chromium.launch(channel="msedge",headless=True,args=["--mute-audio","--use-fake-ui-for-media-stream","--use-fake-device-for-media-stream","--autoplay-policy=no-user-gesture-required"])
            stack.callback(browser.close)
            a,b=[browser.new_page() for _ in range(2)]
        for page in (a,b):
            instrument="window.pcs=[];window.RTCPeerConnection=class extends RTCPeerConnection {constructor(...a){super(...a);pcs.push(this)}}"
            page.add_init_script(instrument)
            if desktop_test:page.evaluate("()=>{"+instrument+"}")
        name(a,"Лена");name(b,"Иван");submit(a,"Создать","Друзья")
        a.locator("#invite").wait_for()
        code=a.evaluate("""async()=> (await (await fetch('/api/invite',{method:'POST',headers:{Authorization:'Bearer '+localStorage.radioToken},body:JSON.stringify({sid:+document.querySelector('.serverButton[aria-current=true]').dataset.id})})).json()).invite""")
        submit(b,"По коду",code)
        if "--five" in sys.argv and not desktop_test:
            five_clients(browser,a,b,code)
            raise SystemExit(0)
        a.locator("#contacts").click();a.get_by_role("button",name="Добавить",exact=True).click()
        b.locator("#contacts").click();b.get_by_role("button",name="Принять",exact=True).click()
        b.get_by_role("button",name="Написать",exact=True).click()
        b.locator("#directText").fill("Личное сообщение");b.locator("#directForm button").click()
        a.get_by_role("button",name="Написать",exact=True).click()
        a.locator("#directHistory").get_by_text("Личное сообщение",exact=False).wait_for()
        b.locator("#directFile").set_input_files(Path(__file__).parent/"public"/"icon.png")
        a.locator("#directHistory").get_by_role("button",name="Открыть фото",exact=False).click()
        a.wait_for_function("document.querySelector('#directHistory img.chatPhoto')?.naturalWidth>0")
        b.locator("#closeFriends").click()
        a.get_by_role("button",name="Позвонить",exact=True).click()
        b.locator("#answer").click()
        for pg in (a,b):pg.locator("#controls").wait_for()
        for pg in (a,b):pg.wait_for_function("pcs.some(pc=>pc.connectionState==='connected')")
        b.locator("#leave").click()
        a.locator("#controls").wait_for(state="hidden")
        for pg in (a,b):pg.evaluate("pcs.length=0")

        a.locator("#soundSettings").click();a.locator("#tab-alertsPage").click()
        assert a.locator("#cueVolume").input_value()=="8"
        assert a.locator("#soundEvents input").count()==28
        a.locator("#soundEvents summary").first.click()
        a.locator('[data-sound="incoming-call"]').uncheck()
        a.locator("#cueVolume").fill("0")
        a.reload();a.locator("#soundSettings").click();a.locator("#tab-alertsPage").click()
        assert a.locator("#cueVolume").input_value()=="0"
        assert not a.locator('[data-sound="incoming-call"]').is_checked()
        a.locator("#closeSound").click()
        a.locator("#profileButton").click();a.locator("#bindLogin").click()
        a.locator("#loginName").fill("qa-user");a.locator("#loginPass").fill("test-only-password-41")
        a.locator("#loginForm button").last.click();a.locator("#loginDialog").wait_for(state="hidden");a.locator("#closeSound").click()
        a.locator("#openPicker").click();a.locator("#stickers [title=hello]").click()
        b.locator("#history .chat-stickers").wait_for()
        a.locator("#manage").click();a.locator("#serverName").fill("Друзья онлайн")
        a.locator("#rotate").click();a.locator("#cancelRotate").click()
        a.get_by_role("button",name="Сохранить название").click();a.get_by_text("Название сохранено.").wait_for()
        a.locator("#closeManage").click()
        photo=Path(__file__).parent/"public"/"icon.png"
        a.locator("#file").set_input_files(photo)
        b.get_by_role("button",name="Открыть фото",exact=False).click()
        b.wait_for_function("document.querySelector('.chatPhoto')?.naturalWidth>0")
        if desktop_test:
            for filename in ["icon.png","icon (1).png"]:
                b.get_by_role("button",name="Сохранить icon.png").click()
                b.locator("#notice").get_by_text("Сохранено в папку загрузок: "+filename,exact=True).wait_for()
                assert (Path(d)/"second"/"TestDownloads"/filename).read_bytes()==photo.read_bytes()
        else:
            with b.expect_download() as downloaded:b.get_by_role("button",name="Сохранить icon.png").click()
            assert downloaded.value.path().read_bytes()==photo.read_bytes()
        a.locator("#message").fill("Проверка связи");a.locator("#composer button[aria-label=Отправить]").click()
        b.locator("#history").get_by_text("Проверка связи",exact=True).first.wait_for()
        original=b.locator("article").filter(has_text="Проверка связи").last
        original.hover();original.locator(".react").click()
        a.wait_for_function("Array.from(document.querySelectorAll('.react')).some(n=>n.textContent.includes('1'))")
        original.get_by_text("Ответить",exact=True).click()
        b.locator("#message").fill("Вижу");a.locator("#typingState").wait_for()
        b.locator("#composer button[aria-label=Отправить]").click()
        a.locator("blockquote").get_by_text("Проверка связи",exact=True).wait_for()
        a.locator("#soundSettings").click();a.locator("#tab-appearance").click()
        a.locator("#avatar").select_option("astronaut");a.locator("#closeSound").click()
        b.locator("#history .avatar.decorated").first.wait_for()
        b.locator("#searchButton").click();b.locator("#query").fill("Проверка");b.locator("#searchForm button").click()
        b.locator("#searchResults").get_by_text("Проверка связи",exact=True).wait_for();b.locator("#closeSearch").click()
        a.evaluate("""()=>{const d=navigator.mediaDevices;window.restoreMic=d.getUserMedia.bind(d);d.getUserMedia=async()=>{throw new DOMException('not granted','NotAllowedError')}}""")
        a.get_by_role("button",name="◖ Игровая").click()
        a.locator("#notice").get_by_text("Доступ к микрофону закрыт.",exact=False).wait_for()
        a.evaluate("navigator.mediaDevices.getUserMedia=window.restoreMic;void 0")
        for page in (a,b):page.get_by_role("button",name="◖ Игровая").click()
        for page in (a,b):page.wait_for_function("pcs.some(p=>p.connectionState==='connected')",timeout=20000)
        for pg in (a,b):
            pg.locator("#callPeople summary").first.click()
            pg.get_by_role("button",name="Сверить код").click()
            pg.locator("#verifyDialog").wait_for()
        code_a=a.locator("#callCode").inner_text()
        assert len(code_a.replace(" ",""))==64 and code_a==b.locator("#callCode").inner_text()
        for pg in (a,b):pg.locator("#closeVerify").click()
        a.get_by_text("Выключить микрофон",exact=True).click()
        b.locator("#callPeople").get_by_text("Микрофон выкл.",exact=True).wait_for()
        slider=a.locator("#callPeople input[type=range]").first
        slider.fill("35");a.wait_for_function("Array.from(document.querySelectorAll('#media audio')).some(n=>Math.abs(n.volume-.85*.35)<.001)")
        a.locator("#deafen").click()
        assert a.locator("#media audio").evaluate_all("nodes => nodes.every(n=>n.muted)")
        a.locator("#deafen").click()
        a.locator("#soundSettings").click()
        a.locator("#noise").uncheck()
        a.wait_for_function("localStorage.radioSound && JSON.parse(localStorage.radioSound).noise===false")
        a.locator("#micTest").click()
        a.get_by_text("Завершить проверку",exact=True).wait_for()
        a.locator("#closeSound").click()
        a.get_by_text("Включить микрофон",exact=True).click()
        # Use synthetic video and audio to verify transport independently of the OS picker.
        a.evaluate("""() => {navigator.mediaDevices.getDisplayMedia=async()=>{const c=document.createElement('canvas');c.width=2560;c.height=1440;const ctx=c.getContext('2d');let x=0;setInterval(()=>{ctx.clearRect(x,0,100,100);x=(x+13)%2400;ctx.fillRect(x,0,100,100);},16);const s=c.captureStream(60);const ac=new AudioContext();const osc=ac.createOscillator(),dst=ac.createMediaStreamDestination();const level=ac.createGain();level.gain.value=.005;osc.connect(level);level.connect(dst);osc.start();await ac.resume();s.addTrack(dst.stream.getAudioTracks()[0]);return s;}}""")
        a.locator(".streamOptions summary").click()
        a.locator("#camera").click();a.locator("#casting").wait_for()
        a.get_by_role("button",name="Выключить камеру").click()
        a.locator("#casting").wait_for(state="hidden")
        a.locator("#quality").select_option("qhd")
        a.locator("#share").click()
        a.locator("#casting").wait_for()
        assert a.evaluate("pcs.every(pc=>pc.getSenders().filter(s=>s.track).length===1)")
        b.get_by_role("button",name="Смотреть",exact=True).click()
        a.wait_for_function("pcs[0].getSenders().some(s=>s.track?.kind==='video')")
        a.locator("#quality").select_option("smooth")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxBitrate===6000000")
        a.locator("#quality").select_option("qhd")
        a.wait_for_function("""()=>{const s=pcs[0].getSenders().find(s=>s.track?.kind==='video');const e=s.getParameters().encodings[0];return e.maxBitrate===16000000 && e.maxFramerate===60;}""")
        b.wait_for_function("document.querySelector('#media video')?.videoWidth>0",timeout=30000)
        measured=b.locator("#media video").evaluate("""async video=>{
          const frames=video.getVideoPlaybackQuality().totalVideoFrames,start=performance.now();
          await new Promise(resolve=>setTimeout(resolve,3000));
          return {width:video.videoWidth,height:video.videoHeight,fps:Math.round(1000*(video.getVideoPlaybackQuality().totalVideoFrames-frames)/(performance.now()-start))};
        }""")
        print("QHD playback sample:",measured)
        a.locator("#quality").select_option("low")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxFramerate===20")
        b.locator("#callPeople").get_by_text("Показывает экран",exact=False).wait_for()
        b.wait_for_function("""async()=>{const pc=pcs[0],r=await pc.getStats();const rx=[...r.values()].filter(s=>s.type==='inbound-rtp' && s.bytesReceived>0);return rx.some(s=>s.kind==='video' && s.framesDecoded>0) && rx.filter(s=>s.kind==='audio').length===2;}""",timeout=20000)
        a.locator("#quality").select_option("broadcast")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxBitrate===21000000")
        a.locator("#quality").select_option("direct")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxBitrate===32000000")
        a.locator("#record").click();a.wait_for_timeout(1200)
        if desktop_test:
            a.locator("#record").click();a.locator("#notice").get_by_text("Сохранено в папку загрузок: Alo-",exact=False).wait_for()
            files=list((Path(d)/"first"/"TestDownloads").glob("Alo-*"))
            assert len(files)==1 and files[0].stat().st_size>500
        else:
            with a.expect_download() as recording:a.locator("#record").click()
            assert recording.value.path().stat().st_size>500
        b.get_by_role("button",name="Выключить звук трансляции").click()
        b.get_by_role("button",name="Включить звук трансляции").wait_for()
        b.get_by_role("button",name="Во весь экран").click()
        b.wait_for_function("document.fullscreenElement?.classList.contains('streamPlayer') || document.querySelector('.streamPlayer.theater')")
        b.get_by_role("button",name="Свернуть").click()
        b.get_by_role("button",name="Закрыть просмотр").click()
        a.wait_for_function("pcs[0].getSenders().filter(s=>s.track).length===1")
        a.locator("#share").click();a.locator("#leave").click()
        b.wait_for_function("pcs[0].connectionState==='closed'")
        b.reload();b.locator("#history").get_by_text("Проверка связи",exact=True).first.wait_for()
        a.locator("#profileButton").click();a.locator("#logout").click();a.locator("#existingLogin").click()
        a.locator("#loginName").fill("qa-user");a.locator("#loginPass").fill("test-only-password-41")
        a.locator("#loginForm button").last.click();a.locator("#profile").get_by_text("Лена").wait_for()
        print("Two Edge clients: chat, invitation, WebRTC voice, synthetic screen video and audio, mute, leave, reload OK")
    finally: server.terminate();server.wait()


