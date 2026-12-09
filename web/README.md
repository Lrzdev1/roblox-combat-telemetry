# Combat Telemetry dashboard

React + TypeScript + Tailwind SPA served by the local app (`api-dotnet/`). The HTTP API it consumes is typed in
`src/lib/types.ts` and `src/lib/api.ts`.

## Develop

Start the .NET app first (it listens on `http://127.0.0.1:7878`), then:

```bash
npm install
npm run dev
```

Open `http://localhost:5173`. Requests to `/api` are proxied to the app.

## Build

```bash
npm run build      # type-check and build into ../api-dotnet/wwwroot
npm run typecheck  # type-check only
```

The build empties `api-dotnet/wwwroot` before writing. Everything (fonts included) is bundled, so the dashboard works
offline.

Client-side routes (`/desync`, `/weapons`, `/setup`) need the app to serve `index.html` as the fallback for
non-`/api` paths.
