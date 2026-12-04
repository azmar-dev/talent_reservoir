import { GlobalWorkerOptions, getDocument, type PDFDocumentProxy } from "pdfjs-dist";
import workerUrl from "pdfjs-dist/build/pdf.worker.min.mjs?url";
import { ZoomIn, ZoomOut } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { useTranslation } from "react-i18next";
import { CvFileError, fetchCvPdf } from "@/api/candidates";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";

// Loaded only with the CV tab (doc 08: pdf.js is code-split). The worker is a same-origin file (CSP worker-src 'self').
GlobalWorkerOptions.workerSrc = workerUrl;

const MAX_PAGES = 40;

/**
 * Shows the sanitized PDF the extractor made (rule 2: never the original) on canvases with pdf.js. Scripts, forms
 * and links in the file are not used: pages are only painted.
 */
const MAX_PDF_BYTES = 64 * 1024 * 1024;

export default function CvViewer({ candidateId, documentId }: { candidateId: string; documentId: string }) {
  const { t } = useTranslation();
  const [pdf, setPdf] = useState<PDFDocumentProxy | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [zoom, setZoom] = useState(1);

  useEffect(() => {
    const abort = new AbortController();
    let task: ReturnType<typeof getDocument> | null = null;
    setPdf(null);
    setError(null);
    fetchCvPdf(candidateId, documentId, abort.signal)
      .then((bytes) => {
        if (abort.signal.aborted) return null;
        if (bytes.byteLength > MAX_PDF_BYTES) throw new Error("too large");
        // The sanitized PDF only (rule 2). No XFA (pdf.js 6 has no eval path): it paints pages, nothing in the file runs.
        task = getDocument({ data: new Uint8Array(bytes), enableXfa: false, useSystemFonts: true });
        return task.promise;
      })
      .then((loaded) => {
        if (loaded && !abort.signal.aborted) setPdf(loaded);
      })
      .catch((e: unknown) => {
        if (abort.signal.aborted) return;
        if (e instanceof CvFileError && e.code === "file_purged") setError(t("cv.purged"));
        else if (e instanceof CvFileError && e.code === "file_archived") setError(t("cv.archived"));
        else setError(t("cv.failed"));
      });
    return () => {
      abort.abort();
      void task?.destroy(); // ends the worker side of this document
    };
  }, [candidateId, documentId, t]);

  if (error) return <Alert variant="info">{error}</Alert>;
  if (!pdf) return <p className="text-sm text-muted-foreground">{t("cv.loading")}</p>;
  const pages = Math.min(pdf.numPages, MAX_PAGES);
  return (
    <div className="flex flex-col gap-3">
      <div className="flex items-center justify-end gap-2 text-sm">
        <span className="me-auto text-muted-foreground">{t("cv.pages", { count: pdf.numPages })}</span>
        <Button size="sm" variant="outline" onClick={() => setZoom((z) => Math.max(0.5, z - 0.25))} aria-label={t("cv.zoomOut")}>
          <ZoomOut className="size-4" aria-hidden />
        </Button>
        <span className="w-12 text-center tabular-nums">{Math.round(zoom * 100)}%</span>
        <Button size="sm" variant="outline" onClick={() => setZoom((z) => Math.min(3, z + 0.25))} aria-label={t("cv.zoomIn")}>
          <ZoomIn className="size-4" aria-hidden />
        </Button>
      </div>
      <div className="flex flex-col items-center gap-4 overflow-x-auto rounded-md bg-muted p-4" data-testid="cv-viewer">
        {Array.from({ length: pages }, (_, i) => (
          <Page key={i} pdf={pdf} number={i + 1} zoom={zoom} />
        ))}
      </div>
      {pdf.numPages > MAX_PAGES && <p className="text-sm text-muted-foreground">{t("cv.truncated", { count: MAX_PAGES })}</p>}
    </div>
  );
}

function Page({ pdf, number, zoom }: { pdf: PDFDocumentProxy; number: number; zoom: number }) {
  const { t } = useTranslation();
  const canvasRef = useRef<HTMLCanvasElement>(null);

  useEffect(() => {
    let cancelled = false;
    let task: { cancel: () => void; promise: Promise<void> } | null = null;
    void pdf.getPage(number).then((page) => {
      const canvas = canvasRef.current;
      if (cancelled || !canvas) return;
      const ratio = window.devicePixelRatio || 1;
      const viewport = page.getViewport({ scale: zoom * 1.3 });
      canvas.width = Math.floor(viewport.width * ratio);
      canvas.height = Math.floor(viewport.height * ratio);
      canvas.style.width = `${Math.floor(viewport.width)}px`;
      canvas.style.height = `${Math.floor(viewport.height)}px`;
      task = page.render({ canvas, viewport, transform: ratio === 1 ? undefined : [ratio, 0, 0, ratio, 0, 0] });
      task.promise.catch(() => undefined);
    });
    return () => {
      cancelled = true;
      task?.cancel();
    };
  }, [pdf, number, zoom]);

  return <canvas ref={canvasRef} className="bg-white shadow" role="img" aria-label={t("cv.page", { number })} />;
}
