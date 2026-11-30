import json
import os
import subprocess
import time
import urllib.error
import urllib.request


def launch_client(playwright, stack, executable, profile, port, local_server):
    """Run the packaged UI on display 2 with isolated storage and silent audio."""
    env = {
        **os.environ,
        "WEBVIEW2_USER_DATA_FOLDER": str(profile),
        "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS": (
            f"--remote-debugging-port={port} --mute-audio --use-fake-ui-for-media-stream "
            "--use-fake-device-for-media-stream --autoplay-policy=no-user-gesture-required"
        ),
    }
    process = subprocess.Popen([str(executable.resolve()), "--test-window"], env=env)
    stack.callback(process.wait, 10)
    stack.callback(process.terminate)
    endpoint = f"http://127.0.0.1:{port}"
    for _ in range(120):
        if process.poll() is not None:
            raise RuntimeError("Тестовый клиент завершился. Проверь подключение второго монитора.")
        try:
            with urllib.request.urlopen(endpoint + "/json/list", timeout=.4) as response:
                if any(target.get("title") == "Переклик" for target in json.load(response)):
                    break
        except OSError:
            pass
        time.sleep(.15)
    browser = playwright.chromium.connect_over_cdp(endpoint)
    browser.new_browser_cdp_session().send("Browser.setDownloadBehavior", {"behavior": "default"})
    page = browser.contexts[0].pages[0]

    def local_api(route):
        request = route.request
        path = request.url.split("radio.invalid", 1)[1]
        req = urllib.request.Request(local_server + path, data=request.post_data_buffer, headers={
            "Authorization": request.headers.get("authorization", ""), "Content-Type": "application/json",
        })
        try:
            response = urllib.request.urlopen(req, timeout=5)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            route.fulfill(status=response.status, body=response.read(), content_type="application/json")

    page.route("https://radio.invalid/api/**", local_api)
    return page
