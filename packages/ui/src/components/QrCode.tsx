import { useEffect, useRef, useState } from "react";
import { toCanvas } from "qrcode";
import { cx } from "../cx";

// The QR primitive (plan #155): the authenticator enrolment and the join-link codes were a page-styled `<canvas>`
// (`canvas.qr` in the server stylesheet) with each page calling `qrcode` itself. The primitive owns both the drawing
// and the look; a caller passes the value it wants encoded.
export interface QrCodeProps {
  value: string;
  id?: string; // anchor for the pages' tests / deep links (#security-qr, the join-link code)
  label?: string; // accessible name — say what the code is for
  size?: number; // canvas pixel size (the CSS box stays the kit's 216 px)
  className?: string;
}

export function QrCode({ value, label = "QR code", size = 240, id, className }: QrCodeProps) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const el = canvas.current;
    if (el == null) return;
    setError(null);
    // `qrcode` returns a promise on the canvas path; a canvas-less environment (jsdom) may resolve without one, so
    // normalise to a promise instead of calling .catch on a possibly-undefined value.
    try {
      void Promise.resolve(toCanvas(el, value, { errorCorrectionLevel: "M", width: size })).catch((e: Error) => setError(e.message));
    } catch (e) {
      setError((e as Error).message);
    }
  }, [value, size]);

  if (error !== null) return <p className="qr-code-error">QR unavailable: {error}</p>;
  return <canvas id={id} ref={canvas} width={size} height={size} className={cx("qr-code", className)} role="img" aria-label={label} />;
}
