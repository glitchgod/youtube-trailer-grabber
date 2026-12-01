# YouTube Cookie Saver

A tiny Chrome / Edge / Brave extension that saves your YouTube sign-in as a `cookies.txt` file for the
YouTube Trailer Grabber plugin. It reads only youtube.com cookies, only when you click it, and sends nothing anywhere.

## Install (unpacked)

1. Download this `cookie-extension` folder.
2. Open `chrome://extensions` (or `edge://extensions`, `brave://extensions`) and turn on **Developer mode**.
3. Click **Load unpacked** and pick the `cookie-extension` folder.
4. Open the extension's **Details** and turn on **Allow in Incognito** (Edge: "Allow in InPrivate").

## Use

1. Open a private window, go to youtube.com and sign in (a spare account is safest).
2. Click the extension, then **Save cookies.txt**.
3. Close the private window **without signing out** (signing out cancels the cookies).
4. In Jellyfin: YouTube Trailer Grabber → Trailer settings → YouTube sign-in → **Upload cookies.txt…** → **Save**.
5. Check it with Tools → Test sign-in.

The file signs in as you, so keep it private and delete it once uploaded.
