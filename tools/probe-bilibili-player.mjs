const port = Number(process.argv[2])
if (!Number.isInteger(port) || port < 1024 || port > 65535)
  throw new Error('Expected a local DevTools port')

async function pages() {
  const response = await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(3000) })
  return (await response.json()).filter(target => {
    const origin = new URL(target.url).origin
    return origin === 'https://bilipc.bilibili.com' && target.type === 'page'
  })
}

async function evaluate(target, expression) {
  const address = new URL(target.webSocketDebuggerUrl)
  if (address.protocol !== 'ws:' || address.hostname !== '127.0.0.1' || Number(address.port) !== port)
    throw new Error('Unexpected DevTools endpoint')

  const socket = new WebSocket(address)
  try {
    return await new Promise((resolve, reject) => {
      const timeout = setTimeout(() => reject(new Error('DevTools did not respond')), 5000)
      socket.addEventListener('open', () => socket.send(JSON.stringify({
        id: 1, method: 'Runtime.evaluate', params: { expression, returnByValue: true, awaitPromise: true }
      })), { once: true })
      socket.addEventListener('error', () => {
        clearTimeout(timeout)
        reject(new Error('DevTools connection failed'))
      }, { once: true })
      socket.addEventListener('message', event => {
        const message = JSON.parse(event.data)
        if (message.id !== 1) return
        clearTimeout(timeout)
        if (message.error || message.result?.exceptionDetails)
          reject(new Error('Player evaluation failed'))
        else
          resolve(message.result?.result?.value)
      })
    })
  } finally {
    socket.close()
  }
}

if (process.argv[3] === '--install-track-fixture') {
  const targets = await pages()
  const playerWindow = targets.find(target => new URL(target.url).pathname === '/player.html')
  const target = playerWindow ?? targets[0]
  if (!target) throw new Error('The official test renderer is unavailable')

  const addFixture = (page, withCaptions) => evaluate(page, `(async () => {
    // A one-second silent PCM stream creates a deterministic native media element.
    const audio = new ArrayBuffer(8044)
    const header = new DataView(audio)
    for (const [offset, value] of [[0, 'RIFF'], [8, 'WAVEfmt '], [36, 'data']]) {
      for (let i = 0; i < value.length; i++) header.setUint8(offset + i, value.charCodeAt(i))
    }
    for (const [offset, value] of [[4, 8036], [16, 16], [24, 8000], [28, 8000], [40, 8000]])
      header.setUint32(offset, value, true)
    for (const [offset, value] of [[20, 1], [22, 1], [32, 1], [34, 8]])
      header.setUint16(offset, value, true)
    new Uint8Array(audio, 44).fill(128)
    const video = document.createElement('video')
    video.preload = 'metadata'
    video.muted = true
    video.style.display = 'none'
    document.body.prepend(video)
    let track = null
    if (${withCaptions}) {
      track = video.addTextTrack('subtitles', 'BiliLyrics CI fixture', 'zh-CN')
      track.addCue(new VTTCue(0, 1, '字幕线路检查'))
      track.mode = 'showing'
    }
    return await new Promise(resolve => {
      const timeout = setTimeout(() => resolve(false), 3000)
      video.addEventListener('loadedmetadata', () => {
        clearTimeout(timeout)
        resolve(!!video.currentSrc && (!track || track.cues.length === 1))
      }, { once: true })
      video.src = URL.createObjectURL(new Blob([audio], { type: 'audio/wav' }))
    })
  })()`)
  const competingPage = targets.find(page => page.id !== target.id && new URL(page.url).pathname === '/index.html')
  if (competingPage && !(await addFixture(competingPage, false)))
    throw new Error('The competing media fixture did not load')
  if (!(await addFixture(target, true))) throw new Error('The timed track fixture did not load')
  console.log('Controlled HTML media fixture with one timed subtitle installed')
  process.exit(0)
}

let videoId = process.argv[3] ?? 'BV1GJ411x7h7'
if (!/^BV[A-Za-z0-9]{10}$/.test(videoId)) throw new Error('Invalid public Bilibili video ID')
let publicTitle = null
let publicVideo = null

async function publicApi(path) {
  const response = await fetch(`https://api.bilibili.com${path}`, {
    signal: AbortSignal.timeout(10000)
  })
  return { httpStatus: response.status, payload: await response.json().catch(() => null) }
}

try {
  const { httpStatus, payload } = await publicApi(`/x/web-interface/view?bvid=${videoId}`)
  console.log('Official public video metadata:', JSON.stringify({
    httpStatus, serviceCode: payload?.code, metadataAvailable: Boolean(payload?.data?.cid)
  }))
  if (payload?.data?.cid) {
    publicTitle = payload.data.title
    publicVideo = payload.data
  } else if (!process.argv[3]) {
    const popular = await publicApi('/x/web-interface/popular?pn=1&ps=10')
    const candidate = popular.payload?.data?.list?.find(video => /^BV[A-Za-z0-9]{10}$/.test(video.bvid))
    console.log('Official public video list:', JSON.stringify({
      httpStatus: popular.httpStatus, serviceCode: popular.payload?.code, playableCandidate: Boolean(candidate)
    }))
    if (candidate) {
      videoId = candidate.bvid
      publicTitle = candidate.title
      publicVideo = candidate
    }
  }
} catch (error) {
  console.log('Official public video metadata request failed:', error.name, error.cause?.code ?? '')
}

if (publicVideo?.cid && publicVideo?.aid) {
  console.log('Official public video caption list:', JSON.stringify({
    count: Array.isArray(publicVideo.subtitle?.list) ? publicVideo.subtitle.list.length : null
  }))
  try {
    const { httpStatus, payload } = await publicApi(`/x/player/v2?aid=${publicVideo.aid}&cid=${publicVideo.cid}&bvid=${videoId}`)
    const tracks = payload?.data?.subtitle?.subtitles
    console.log('Official player caption list:', JSON.stringify({
      httpStatus, serviceCode: payload?.code,
      count: Array.isArray(tracks) ? tracks.length : null,
      loginRequired: payload?.data?.subtitle?.need_login_subtitle === true
    }))
  } catch (error) {
    console.log('Official player caption list request failed:', error.name, error.cause?.code ?? '')
  }
}

const inspect = `(() => ({
  ready: document.readyState,
  searchInputs: Array.from(document.querySelectorAll('input')).slice(0, 8).map(i => ({
    type: i.type, placeholder: i.placeholder, label: i.getAttribute('aria-label')
  })),
  selectedPlayers: window.selectedPlayers ? Object.keys(window.selectedPlayers).length : null,
  playerApi: window.BigPlayer ? Object.keys(window.BigPlayer).slice(0, 20) : [],
  bridgeApi: window.biliBridgePc ? Object.keys(window.biliBridgePc).slice(0, 16) : [],
  route: location.pathname.replace(/BV[a-zA-Z0-9]+/g, '<video>'),
  buttons: Array.from(document.querySelectorAll('button')).length,
  videoLinks: Array.from(document.querySelectorAll('a')).filter(a =>
    /bilipc:|\\/video\\/|[?&]bvid=/i.test(a.href)).slice(0, 4).map(a => ({
      protocol: new URL(a.href).protocol,
      path: new URL(a.href).pathname.replace(/BV[a-zA-Z0-9]+/g, '<video>')
    })),
  players: Array.from(document.querySelectorAll('video')).map(v => ({
    ready: v.readyState,
    playing: !v.paused,
    time: Math.round(v.currentTime * 1000),
    tracks: Array.from(v.textTracks, t => ({ kind: t.kind, mode: t.mode, cues: t.cues?.length ?? 0 }))
  })),
  playerGlobals: Object.keys(window).filter(k => /player|subtitle|bilibili|bridge|ipc/i.test(k)).slice(0, 20)
}))()`

const openOfficialVideo = `(() => {
  const element = Array.from(document.querySelectorAll('a')).find(a => {
    try {
      const link = new URL(a.href)
      return (link.protocol === 'https:' && link.hostname.endsWith('.bilibili.com') &&
              (/\\/video\\/BV[A-Za-z0-9]+/.test(link.pathname) || link.searchParams.has('bvid'))) ||
             (link.protocol === 'bilipc:' && /BV[A-Za-z0-9]+/.test(link.href))
    } catch { return false }
  })
  if (!element) return false
  element.click()
  return true
})()`

let initial = []
for (let i = 0; i < 12; i++) {
  initial = await pages()
  let loaded = false
  for (const page of initial) {
    const state = await evaluate(page, inspect).catch(() => null)
    if (state && (state.buttons || state.videoLinks.length || state.players.length)) loaded = true
  }
  if (loaded) break
  await new Promise(resolve => setTimeout(resolve, 1500))
}
for (const page of initial)
  console.log('Initial player surface:', JSON.stringify(await evaluate(page, inspect)))
let opened = false
for (const page of initial) {
  if (await evaluate(page, openOfficialVideo)) {
    opened = true
    break
  }
}
if (!opened) {
  for (const page of initial) {
    const searched = await evaluate(page, `(() => {
      const input = Array.from(document.querySelectorAll('input')).find(input =>
        input.type === 'search' || /搜索|search/i.test(input.placeholder + (input.getAttribute('aria-label') || '')));
      if (!input) return false;
      input.focus();
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(publicTitle || videoId)});
      input.dispatchEvent(new Event('input', { bubbles: true }));
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
      input.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', bubbles: true }));
      return true;
    })()`).catch(() => false)
    if (!searched) continue;
    console.log('Entered a public video ID into official client search')
    await new Promise(resolve => setTimeout(resolve, 6000))
    for (const resultPage of await pages()) {
      if (await evaluate(resultPage, openOfficialVideo).catch(() => false)) {
        opened = true
        break
      }
      if (publicTitle && await evaluate(resultPage, `(() => {
        const title = ${JSON.stringify(publicTitle)};
        const card = Array.from(document.querySelectorAll('[title]')).find(el => el.getAttribute('title') === title);
        if (!card) return false;
        card.click();
        return true;
      })()`).catch(() => false)) {
        opened = true
        break
      }
    }
    break
  }
}
if (!opened && publicVideo?.aid && publicVideo?.cid) {
  for (const page of await pages()) {
    if (!new URL(page.url).pathname.endsWith('index.html')) continue;
    const url = `https://www.bilibili.com/video/${videoId}`
    const result = await evaluate(page, `(async () => {
      const bridge = window.biliBridgePc;
      if (!bridge || typeof bridge.callNative !== 'function') return 'bridge-unavailable';
      // The 1.21.0 share-card entry resolves a video URL before opening a native player.
      const share = new URL('/assets/index.2868c994.js', location.origin);
      const response = await fetch(share);
      if (!response.ok) return 'share-entry-unavailable';
      const source = await response.text();
      const call = source.match(/await ([$\\w]+)\\(p\\);[$\\w]+\\(["']window\\/openPlayerWindow/);
      if (!call) return 'player-resolver-unavailable';
      for (const entry of source.matchAll(/import\\s*\\{([^}]+)\\}\\s*from\\s*["'](\\.\\/[^"']+)["']/g)) {
        const binding = entry[1].split(',').map(item => item.trim().split(/\\s+as\\s+/))
          .find(parts => (parts[1] || parts[0]) === call[1]);
        if (!binding) continue;
        const dependency = new URL(entry[2], share);
        if (dependency.origin !== location.origin) return 'unexpected-resolver-origin';
        const resolver = (await import(dependency.href))[binding[0]];
        if (typeof resolver !== 'function') return 'invalid-player-resolver';
        const data = await resolver(${JSON.stringify(url)});
        if (!data) return 'video-resolver-returned-no-data';
        await bridge.callNative('window/openPlayerWindow', data);
        return 'opened';
      }
      return 'player-resolver-import-unavailable';
    })()`).catch(error => error.message)
    console.log('Official player window call:', result)
    opened = result === 'opened';
    break
  }
}
console.log('Official video link opened:', opened)
if (opened) await new Promise(resolve => setTimeout(resolve, 12000))
for (const page of await pages())
  console.log('Player surface:', JSON.stringify(await evaluate(page, inspect)))
