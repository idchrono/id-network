// The one attachment download the Diagnostics page offers twice (plan #171's doctor report, spec #300's route-trace
// report): a raw GET with the Bearer header — api() parses JSON, an attachment needs the header on a response the JSON
// wrapper would choke on —, the filename from the server's content-disposition (its UTC stamp is the report's
// identity), then bridge first (the Android WebView drops blob: anchor clicks) and the object-URL anchor for browsers.
// A 401 goes back to the gate; any other failure toasts "<what> download failed: …".
import { downloadBlob } from "../../transport";

export interface AttachmentRequest {
  path: string; // the GET route answering the attachment
  fallbackName: string; // used when the response carries no content-disposition filename
  mimeType: string;
  token: string | null;
  what?: string; // the toast's subject — "report" by default
  onUnauthorized: () => void;
  toast: (msg: string, isErr?: boolean) => void;
}

export async function downloadAttachment({ path, fallbackName, mimeType, token, what = "report", onUnauthorized, toast }: AttachmentRequest): Promise<void> {
  try {
    const res = await fetch(path, { headers: token ? { Authorization: "Bearer " + token } : {} });
    if (res.status === 401) {
      onUnauthorized();
      return;
    }

    if (!res.ok) {
      toast(`${what} download failed: HTTP ${res.status}`, true);
      return;
    }

    const disposition = res.headers.get("Content-Disposition") ?? "";
    const fileName = /filename="?([^"]+)"?/.exec(disposition)?.[1] ?? fallbackName;
    const blob = await res.blob();
    if (await downloadBlob(fileName, mimeType, blob)) return; // native shell took the bytes — no anchor
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  } catch (e) {
    toast(`${what} download failed: ${(e as Error).message}`, true);
  }
}
