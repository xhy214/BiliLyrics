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

const inspect = `(() => ({
  ready: document.readyState,
  playerNavigation: typeof window.handleGoToPlayer === 'function' ?
    String(window.handleGoToPlayer).slice(0, 480) : null,
  playerLoader: typeof window.loadBiliPlayer === 'function' ?
    String(window.loadBiliPlayer).slice(0, 280) : null,
  selectedPlayers: window.selectedPlayers && {
    type: typeof window.selectedPlayers,
    keys: Object.keys(window.selectedPlayers).slice(0, 12)
  },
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
  playerGlobals: Object.keys(window).filter(k => /player|subtitle|bilibili/i.test(k)).slice(0, 20)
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
console.log('Official video link opened:', opened)
if (opened) await new Promise(resolve => setTimeout(resolve, 12000))
for (const page of await pages())
  console.log('Player surface:', JSON.stringify(await evaluate(page, inspect)))
