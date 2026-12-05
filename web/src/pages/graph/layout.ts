import ELK from 'elkjs/lib/elk-api'
import elkWorkerUrl from 'elkjs/lib/elk-worker.min.js?url'
import type { GraphDto } from '@/api/types'

// ELK runs in a web worker so layouts of ~1500 nodes don't block the UI.
let elk: InstanceType<typeof ELK> | null = null
function getElk() {
  if (!elk) elk = new ELK({ workerUrl: elkWorkerUrl })
  return elk
}

export interface Positions {
  [id: string]: { x: number; y: number }
}

export const NODE_SIZE = { small: { w: 190, h: 36 }, large: { w: 220, h: 48 } }

export async function layoutGraph(graph: GraphDto, large: boolean): Promise<Positions> {
  const size = large ? NODE_SIZE.large : NODE_SIZE.small
  const ids = new Set(graph.nodes.map((n) => n.id))
  const big = graph.nodes.length > 600
  const elkGraph = {
    id: 'root',
    layoutOptions: {
      'elk.algorithm': 'layered',
      'elk.direction': 'RIGHT',
      'elk.layered.spacing.nodeNodeBetweenLayers': large ? '120' : '70',
      'elk.spacing.nodeNode': large ? '40' : '14',
      'elk.spacing.componentComponent': '60',
      'elk.layered.nodePlacement.strategy': big ? 'SIMPLE' : 'NETWORK_SIMPLEX',
      'elk.layered.crossingMinimization.strategy': 'LAYER_SWEEP',
      'elk.layered.thoroughness': big ? '1' : '7',
      'elk.separateConnectedComponents': 'true',
      'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
      'elk.edgeRouting': 'POLYLINE',
    },
    children: graph.nodes.map((n) => ({ id: n.id, width: size.w, height: size.h })),
    edges: graph.edges
      .filter((e) => e.source !== e.target && ids.has(e.source) && ids.has(e.target))
      .map((e) => ({ id: e.id, sources: [e.source], targets: [e.target] })),
  }
  try {
    const res = await getElk().layout(elkGraph)
    const out: Positions = {}
    for (const c of res.children ?? []) out[c.id] = { x: c.x ?? 0, y: c.y ?? 0 }
    return out
  } catch {
    return gridLayout(graph, size)
  }
}

function gridLayout(graph: GraphDto, size: { w: number; h: number }): Positions {
  const cols = Math.max(1, Math.ceil(Math.sqrt(graph.nodes.length)))
  const out: Positions = {}
  graph.nodes.forEach((n, i) => {
    out[n.id] = { x: (i % cols) * (size.w + 40), y: Math.floor(i / cols) * (size.h + 30) }
  })
  return out
}
