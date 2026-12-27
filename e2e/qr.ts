import type { Locator } from '@playwright/test';
import jsQR from 'jsqr';

/** Draws an on-screen SVG on a canvas and reads the QR code in it, as a phone camera would. Null when it is unreadable. */
export async function readQr(svg: Locator): Promise<string | null> {
  const image = await svg.evaluate(async (el) => {
    const side = 600;
    const copy = el.cloneNode(true) as SVGElement;
    copy.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
    copy.setAttribute('width', String(side)); copy.setAttribute('height', String(side));
    const img = new Image();
    img.src = 'data:image/svg+xml,' + encodeURIComponent(copy.outerHTML);
    await img.decode();
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = side;
    const ctx = canvas.getContext('2d')!;
    ctx.drawImage(img, 0, 0, side, side);
    return { data: Array.from(ctx.getImageData(0, 0, side, side).data), side };
  });
  return jsQR(Uint8ClampedArray.from(image.data), image.side, image.side)?.data ?? null;
}
