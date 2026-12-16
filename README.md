# VRChat ProTV YT-FIXER

by **DjayLSD**

One prefab that makes YouTube links play again in a world that already uses ProTV. It is made for every visitor on PC, Quest and iOS, and nobody has to install anything on their computer.

## What it does

When a YouTube link fails to load in your ProTV player, the prefab asks a small Cloudflare Worker for a playable stream of that video and loads it in the same player.

- Links that load normally are never touched.
- Twitch, direct files and every other source are left alone.
- The whole instance stays in sync through ProTV as usual, and the player keeps showing the original YouTube link as the title.
- Nothing runs on visitors' computers. The world only loads links from the Worker.

## Install

1. In Unity: **Assets > Import Package > Custom Package** and pick `ProTV_YT-FIXER.unitypackage`.
2. Drag the prefab **Assets/ProTV_YT-FIXER/ProTV YT-FIXER** into your scene. It links itself to your ProTV player and installs itself.
3. Save the scene and upload the world.

A world with several ProTV players: **Tools > ProTV YT-FIXER > Install** adds the fix to every player in the scene.

## In VRChat

- Visitors need **Allow Untrusted URLs** switched on in their settings.
- For Public and Group Public instances, add `tv.ytfix.workers.dev` to the world's **Video Player Allowed Domains** on the VRChat website.

## The Worker

Out of the box the prefab uses the shared Worker of DjayLSD, `https://tv.ytfix.workers.dev`. It is free and there is nothing to set up. Every world that uses it shares one daily allowance (see below). When that is used up, YouTube links fail until it resets at midnight UTC.

For a busy world, run your own Worker on a free Cloudflare account:

[![Deploy to Cloudflare](https://deploy.workers.cloudflare.com/button)](https://deploy.workers.cloudflare.com/?url=https://github.com/ThaEngineerGurl/VRChat_ProTV_YT-FIXER)

Or, with Node.js installed, from a copy of this repository:

```
npx wrangler login
npx wrangler deploy
```

It gives you an address, for example `https://tv.your-name.workers.dev`. Opening it in a browser shows `ProTV YT-FIXER by DjayLSD`. Then:

1. Select the **ProTV YT-FIXER** object in your scene.
2. Paste the address in **Worker Address** and click **Rebuild Link Tables**.
3. Use the domain of your own Worker in **Video Player Allowed Domains**.

## Good to know

- YouTube sometimes refuses a request that comes from Cloudflare and asks to confirm it is not a bot. That link then fails with a short message; try it again a little later. The Worker asks once per video and does not try to get around that check.
- The free Cloudflare plan allows 100,000 requests a day. PC players stream through the Worker (about 600 requests per viewer per hour, up to 720p). Quest and iOS players receive YouTube's own playlist and fetch the video directly (up to 1080p).
- Made with ProTV 3.0.0-beta.31 and VRChat Worlds SDK 3.10.6.
- Status: the PC path is tested in the Unity editor with ProTV's AVPro player. Quest and iOS receive YouTube's standard playlist and are waiting for in-game confirmation.

## What is in this repository

| Path | What it is |
| --- | --- |
| `ProTV_YT-FIXER.unitypackage` | The Unity package: prefab, ProTV plugin and installer |
| `Unity/Assets/ProTV_YT-FIXER/` | The same files, unpacked |
| `worker.js`, `wrangler.toml`, `package.json` | The Cloudflare Worker |

## Check that the Worker is alive

Open `https://tv.ytfix.workers.dev/health` in a browser, or `/health` on your own Worker. It lists how many videos it has served and how many lookups YouTube refused.
