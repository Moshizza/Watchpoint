import { connect, createServer, type AddressInfo } from 'node:net';

export interface CuttingProxy {
  readonly url: string;
  /** The first byte that each answer with a file began at, in order. */
  readonly begins: number[];
  close(): Promise<void>;
}

/** A way to the node that breaks in the middle of the first `cuts` answers that download a file by a ticket (spec FIL §6.6), after `bytes`. */
export async function cuttingProxy(nodeUrl: string, options: { cuts: number; bytes: number }): Promise<CuttingProxy> {
  const target = new URL(nodeUrl);
  const begins: number[] = [];
  const sockets = new Set<{ destroy(): void }>();
  const server = createServer((client) => {
    const node = connect(Number(target.port), target.hostname);
    let left: number | undefined;
    sockets.add(client).add(node);
    const end = () => {
      client.destroy();
      node.destroy();
      sockets.delete(client);
      sockets.delete(node);
    };
    client.on('data', (data) => {
      const text = data.toString('latin1');
      if (/^GET \/api\/v1\/files\/[^ ]+\/content\?ticket=/.test(text)) {
        begins.push(Number(/^range: bytes=(\d+)-/im.exec(text)?.[1] ?? 0));
        left = begins.length <= options.cuts ? options.bytes : undefined;
      }
      node.write(data);
    });
    node.on('data', (data) => {
      if (left !== undefined && data.length >= left) {
        client.end(data.subarray(0, left));
        node.destroy();
        return;
      }
      left = left === undefined ? undefined : left - data.length;
      client.write(data);
    });
    for (const socket of [client, node]) {
      socket.on('error', end);
      socket.on('close', () => {
        if (left === undefined || socket === client) {
          end();
        }
      });
    }
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return {
    url: `http://127.0.0.1:${(server.address() as AddressInfo).port}`,
    begins,
    close: async () => {
      for (const socket of sockets) {
        socket.destroy();
      }
      await new Promise((resolve) => server.close(resolve));
    },
  };
}
