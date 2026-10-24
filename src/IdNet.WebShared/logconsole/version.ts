// Trivial module proving the @shared wiring between this folder (src/IdNet.WebShared) and BOTH SPAs:
// tsconfig paths + vite resolve.alias in IdNet.Client.Core/Web/ui and IdNet.Server/Web/ui must all agree
// for it to import (plan log-search-console, Phase 0). Later phases grow this folder into the shared LogConsole.
export const LOGCONSOLE_SHARED = "logconsole-shared-v1";
