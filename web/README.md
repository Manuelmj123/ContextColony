# ContextColony dashboard (`web/`)

React + TypeScript single-page app for ContextColony. It is built to `web/dist`, and the Docker image serves it from the API's `wwwroot`.

## Stack

Vite 8 · React 19 · TypeScript 6 · Tailwind CSS v4 (`@tailwindcss/vite`) · TanStack Query 5 · React Router 7 ·
`@microsoft/signalr` · `@xyflow/react` + `elkjs` (ELK layered layout in a web worker) · Recharts 3 · lucide-react ·
`marked` + DOMPurify (sanitized markdown). There is no UI kit: the small set of components lives in `src/components/ui`.

Requires Node 20.19+ (or 22.12+).

## Development

```bash
cd web
npm install
npm run dev          # http://localhost:5173
```

The dev server proxies `/api`, `/hubs` (WebSockets), `/mcp` and `/health` to the backend at `http://localhost:8080`.
To use a different backend, set `COLONY_API_URL`, for example `COLONY_API_URL=http://localhost:5080 npm run dev`.

Start the backend with `docker compose up` from the repository root, or run `src/ContextColony.Api`. On a fresh database
the dashboard opens the first-run wizard at `/welcome`.

## Scripts

| Command | What it does |
|---|---|
| `npm run dev` | Vite dev server with HMR and API proxy |
| `npm run build` | Type-check (`tsc -b`) and build the production bundle to `dist/` |
| `npm run typecheck` | Type-check only |
| `npm run lint` | ESLint (flat config, typescript-eslint, react-hooks) |
| `npm run preview` | Serve `dist/` locally (uses the same proxy) |

## Layout

```
src/
  api/          types.ts (every API type mirrors the C# contracts), client.ts (fetch wrapper, problem+json),
                one module per area (auth, workspaces, repositories, graph, knowledge, search, agents, settings), keys.ts
  lib/          session (auth + current workspace), realtime (SignalR -> query invalidation), theme, markdown, utils
  components/   ui/ (Button, Card, Badge, Dialog/Sheet, Tabs, Table, Input/Select/Switch, Toast, EmptyState, Skeleton,
                CodeBlock, Kbd, Tooltip, Popover), layout/ (shell, sidebar, command palette), charts/ (lazy Recharts)
  features/     shared flows: repository form, AI provider editor, agent creation + setup snippets, knowledge sheet/dialogs
  pages/        Overview, Repositories (+detail), Graph, Knowledge, Learning, Agents, Playground, Settings, Login, onboarding
```

If the backend contract changes, the fix usually touches only `src/api/types.ts` or one module in `src/api/`.

## Conventions

- All data comes from the REST API. Empty data shows an empty state and a call to action.
- Auth uses a cookie session (`credentials: 'include'`). A 401 clears the session and sends the user to `/login`.
  Errors are parsed from RFC 7807 problem+json, and failed mutations show a toast.
- Realtime: the app connects to `/hubs/events`, calls `JoinWorkspace(id)` and handles `"event"` messages. Each event type
  invalidates the related query areas (`['ws', id, area]`), and invalidations are batched every 600 ms. The client
  reconnects automatically.
- Markdown from knowledge entries or agents is untrusted. It is rendered only through `renderMarkdown()`
  (marked + DOMPurify, with no raw HTML, images or styles).
- Pages are lazy-loaded. The graph (xyflow + ELK worker) and Recharts are separate chunks.
