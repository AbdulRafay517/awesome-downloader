import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createDispatcher, createLineReader, encodeLine } from '../sidecar/protocol.mjs';

test('encodeLine terminates one JSON object with a newline', () => {
  assert.equal(encodeLine({event:'ready'}), '{"event":"ready"}\n');
});
test('line reader reassembles split chunks and skips invalid lines', () => {
  const got = [], bad = [];
  const read = createLineReader(m => got.push(m), e => bad.push(e));
  read('{"id":1,"meth'); read('od":"a"}\n{oops}\n{"id":2,"method":"b"}\n');
  assert.deepEqual(got, [{id:1,method:'a'},{id:2,method:'b'}]);
  assert.equal(bad.length, 1);
});
test('dispatcher maps results, errors and unknown methods to responses', async () => {
  const sent = [];
  const dispatch = createDispatcher({ handlers: { ok: p => p.x * 2, none: () => undefined, boom: async () => { throw new Error('nope'); } }, send: m => sent.push(m) });
  await dispatch({id:1, method:'ok', params:{x:2}});
  await dispatch({id:2, method:'none'});
  await dispatch({id:3, method:'boom'});
  await dispatch({id:4, method:'missing'});
  assert.deepEqual(sent, [{id:1,result:4},{id:2,result:null},{id:3,error:{message:'nope'}},{id:4,error:{message:'Unknown method: missing'}}]);
});
test('dispatcher ignores messages without an integer id', async () => {
  const sent = [];
  await createDispatcher({ handlers: { ok: () => 1 }, send: m => sent.push(m) })({method:'ok'});
  assert.deepEqual(sent, []);
});
