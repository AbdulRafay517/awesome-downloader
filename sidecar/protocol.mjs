import { StringDecoder } from 'node:string_decoder';

export function encodeLine(value) {
  return `${JSON.stringify(value)}\n`;
}

export function createLineReader(onMessage, onInvalid) {
  const decoder = new StringDecoder('utf8');
  let pending = '';
  return chunk => {
    pending += typeof chunk === 'string' ? chunk : decoder.write(chunk);
    const lines = pending.split('\n');
    pending = lines.pop();
    for (const line of lines) {
      if (!line.trim()) continue;
      try {
        const value = JSON.parse(line);
        if (value === null || typeof value !== 'object' || Array.isArray(value)) {
          throw new Error('Message must be a JSON object');
        }
        onMessage(value);
      } catch (error) {
        onInvalid(error);
      }
    }
  };
}

export function createDispatcher({ handlers, send }) {
  return async message => {
    const { id, method, params } = message;
    if (!Number.isInteger(id)) return;
    try {
      if (!Object.hasOwn(handlers, method)) throw new Error(`Unknown method: ${method}`);
      send({ id, result: (await handlers[method](params)) ?? null });
    } catch (error) {
      send({ id, error: { message: error?.message ?? String(error) } });
    }
  };
}
