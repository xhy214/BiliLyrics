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

async function fulfillSubtitleFixture(target, text) {
  const url = 'https://subtitle.bilibili.com/bililyrics-ci-fixture.json'
  const socket = new WebSocket(target.webSocketDebuggerUrl)
  try {
    await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('Network subtitle fixture timed out')), 6000)
      const send = (id, method, params) => socket.send(JSON.stringify({ id, method, params }))
      const fail = message => { clearTimeout(timer); reject(new Error(message)) }
      socket.addEventListener('error', () => fail('Could not connect the network subtitle fixture'), { once: true })
      socket.addEventListener('open', () => send(1, 'Fetch.enable', { patterns: [{ urlPattern: url }] }), { once: true })
      socket.addEventListener('message', event => {
        const message = JSON.parse(event.data)
        if (message.error) { fail('DevTools rejected the fixture command'); return }
        if (message.id === 1) {
          send(2, 'Runtime.evaluate', {
            expression: `fetch(${JSON.stringify(url)}).then(response => response.json())`,
            awaitPromise: true,
            returnByValue: true
          })
        } else if (message.method === 'Fetch.requestPaused') {
          if (message.params.request.url !== url) {
            fail('Unexpected URL intercepted by the fixture')
            return
          }
          send(3, 'Fetch.fulfillRequest', {
            requestId: message.params.requestId,
            responseCode: 200,
            responseHeaders: [
              { name: 'Content-Type', value: 'application/json' },
              { name: 'Access-Control-Allow-Origin', value: 'https://bilipc.bilibili.com' }
            ],
            body: Buffer.from(JSON.stringify({ body: [{ from: 0, to: 1, content: text }] })).toString('base64')
          })
        } else if (message.id === 2) {
          if (message.result?.exceptionDetails || !message.result?.result?.value?.body) {
            fail('The renderer did not receive the controlled subtitle response')
            return
          }
          clearTimeout(timer)
          resolve()
        }
      })
    })
  } finally {
    socket.close()
  }
}

if (['--install-track-fixture', '--install-network-fixture'].includes(process.argv[3])) {
  const network = process.argv[3] === '--install-network-fixture'
  const fixtureCaption = '字幕线路检查'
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
    for (const old of document.querySelectorAll('[data-bililyrics-fixture]')) old.remove()
    const video = document.createElement('video')
    video.dataset.bililyricsFixture = 'true'
    video.preload = 'metadata'
    video.muted = true
    video.style.display = 'none'
    document.body.prepend(video)
    let track = null
    if (${withCaptions}) {
      track = video.addTextTrack('subtitles', 'BiliLyrics CI fixture', 'zh-CN')
      track.addCue(new VTTCue(0, 1, ${JSON.stringify(fixtureCaption)}))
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
  if (!(await addFixture(target, !network))) throw new Error('The timed track fixture did not load')
  if (network) {
    await evaluate(target, `(() => {
      const rendered = document.createElement('div')
      rendered.dataset.bililyricsFixture = 'true'
      rendered.className = 'bili-subtitle-x-subtitle-panel-major-group'
      rendered.textContent = ${JSON.stringify(fixtureCaption)}
      document.body.prepend(rendered)
      return true
    })()`)
    await fulfillSubtitleFixture(target, fixtureCaption)
  }
  console.log(network ? 'Controlled subtitle response supplied through DevTools' :
    'Controlled HTML media fixture with one timed subtitle installed')
  process.exit(0)
}

const findCaptioned = process.argv[3] === '--find-captioned-sample'
let videoId = findCaptioned ? 'BV1GJ411x7h7' : process.argv[3] ?? 'BV1GJ411x7h7'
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
  } else if (!process.argv[3] || findCaptioned) {
    const popular = await publicApi('/x/web-interface/popular?pn=1&ps=10')
    const candidates = (popular.payload?.data?.list ?? []).filter(video => /^BV[A-Za-z0-9]{10}$/.test(video.bvid))
    let candidate = candidates[0]
    if (findCaptioned) {
      candidate = null
      for (const video of candidates.slice(0, 8)) {
        const data = (await publicApi(`/x/player/v2?aid=${video.aid}&cid=${video.cid}&bvid=${video.bvid}`)).payload?.data
        if (data?.subtitle?.subtitles?.length) {
          candidate = video
          break
        }
      }
    }
    console.log('Official public video list:', JSON.stringify({
      httpStatus: popular.httpStatus, serviceCode: popular.payload?.code,
      playableCandidate: Boolean(candidate), captionedSampleSearch: findCaptioned, bvid: candidate?.bvid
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
  livePlayerApi: window.biliPlayer && {
    keys: Object.keys(window.biliPlayer).slice(0, 24),
    methods: Object.getOwnPropertyNames(Object.getPrototypeOf(window.biliPlayer)).filter(k =>
      /subtitle|caption|track|time|video/.test(k.toLowerCase())).slice(0, 24)
  },
  captionControls: Array.from(document.querySelectorAll('[class*="subtitle"]')).slice(0, 18).map(el => ({
    class: el.className, attrs: el.getAttributeNames()
  })),
  bridgeApi: window.biliBridgePc ? Object.keys(window.biliBridgePc).slice(0, 16) : [],
  route: location.pathname.replace(/BV[a-zA-Z0-9]+/g, '<video>'),
  buttons: Array.from(document.querySelectorAll('button')).length,
  videoLinks: Array.from(document.querySelectorAll('a')).filter(a =>
    /bilipc:|\\/video\\/|[?&]bvid=/i.test(a.href)).slice(0, 4).map(a => ({
      protocol: new URL(a.href).protocol,
      path: new URL(a.href).pathname.replace(/BV[a-zA-Z0-9]+/g, '<video>')
    })),
  players: Array.from(document.querySelectorAll('video, bwp-video')).map(v => ({
    tag: v.localName, hasSource: Boolean(v.currentSrc || v.src),
    duration: Number.isFinite(v.duration) ? Math.round(v.duration) : null,
    ready: v.readyState,
    playing: !v.paused,
    time: Math.round(v.currentTime * 1000),
    tracks: Array.from(v.textTracks || [], t => ({ kind: t.kind, mode: t.mode, cues: t.cues?.length ?? 0 }))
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
    const parameters = { type: 'ugc', bvid: videoId, fromSpmid: 'main.chat.0.0.pv' };
    const result = await evaluate(page, `(async () => {
      const bridge = window.biliBridgePc;
      if (!bridge || typeof bridge.callNative !== 'function') return 'bridge-unavailable';
      await bridge.callNative('window/openPlayerWindow', ${JSON.stringify(parameters)});
      return 'opened';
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
