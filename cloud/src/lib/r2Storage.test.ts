import assert from 'node:assert/strict';
import test from 'node:test';
import { signR2PresignedUrl } from './r2Storage.ts';

test('signR2PresignedUrl produces valid deterministic SigV4 URL for PUT and GET', async () => {
  const fixedNow = new Date('2026-12-29T08:00:00.000Z');
  const put = await signR2PresignedUrl({
    accountId: '0123456789abcdef',
    accessKeyId: 'testkey',
    secretAccessKey: 'testsecret',
    bucket: 'rtmeeting-private',
    key: 'meetings/abc-123/audio/mic.opus',
    method: 'PUT',
    ttlSeconds: 600,
    contentType: 'audio/ogg',
    contentLength: 4096,
    now: fixedNow,
  });

  assert.equal(put.method, 'PUT');
  assert.ok(put.url.startsWith('https://0123456789abcdef.r2.cloudflarestorage.com/rtmeeting-private/meetings/abc-123/audio/mic.opus?'));
  const parsedPut = new URL(put.url);
  assert.equal(parsedPut.searchParams.get('X-Amz-Algorithm'), 'AWS4-HMAC-SHA256');
  assert.equal(parsedPut.searchParams.get('X-Amz-Date'), '20261229T080000Z');
  assert.equal(parsedPut.searchParams.get('X-Amz-Expires'), '600');
  assert.equal(parsedPut.searchParams.get('X-Amz-SignedHeaders'), 'content-length;content-type;host');
  assert.match(parsedPut.searchParams.get('X-Amz-Signature') ?? '', /^[0-9a-f]{64}$/);
  assert.equal(put.headers['Content-Type'], 'audio/ogg');

  const get = await signR2PresignedUrl({
    accountId: '0123456789abcdef',
    accessKeyId: 'testkey',
    secretAccessKey: 'testsecret',
    bucket: 'rtmeeting-private',
    key: 'meetings/abc-123/audio/mic.opus',
    method: 'GET',
    ttlSeconds: 300,
    now: fixedNow,
  });
  const parsedGet = new URL(get.url);
  assert.equal(parsedGet.searchParams.get('X-Amz-SignedHeaders'), 'host');
  assert.match(parsedGet.searchParams.get('X-Amz-Signature') ?? '', /^[0-9a-f]{64}$/);
});
