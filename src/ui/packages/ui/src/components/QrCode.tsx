import { QRCodeSVG } from 'qrcode.react';

/**
 * A code to scan with a phone, black on white in every theme, with the margin that scanners need. It is an SVG without styles of its
 * own, so it also works on pages whose content policy forbids them. `title` says to a screen reader what it is.
 */
export function QrCode({ value, title, testId }: { value: string; title: string; testId?: string }) {
  return (
    <QRCodeSVG
      value={value}
      size={192}
      marginSize={4}
      title={title}
      data-testid={testId}
      className="mx-auto rounded-md"
    />
  );
}
