import type { Env, IBlobStorage, PresignedUrl } from '../types.ts';
import { hmacSha256Hex, hmacSha256Raw, sha256Hex } from './crypto.ts';

function encodeRfc3986(value: string): string {
  return encodeURIComponent(value).replace(
    /[!'()*]/g,
    (ch) => `%${ch.charCodeAt(0).toString(16).toUpperCase()}`
  );
}

function formatAmzDate(date: Date): { amzDate: string; dateStamp: string } {
  const iso = date.toISOString().replace(/[:-]|\.\d{3}/g, '');
  return {
    amzDate: iso,
    dateStamp: iso.slice(0, 8),
  };
}

async function getSigningKey(
  secretKey: string,
  dateStamp: string,
  region: string,
  service: string
): Promise<Uint8Array> {
  const encoder = new TextEncoder();
  const kDate = await hmacSha256Raw(encoder.encode(`AWS4${secretKey}`), dateStamp);
  const kRegion = await hmacSha256Raw(kDate, region);
  const kService = await hmacSha256Raw(kRegion, service);
  return hmacSha256Raw(kService, 'aws4_request');
}

export async function signR2PresignedUrl(params: {
  accountId: string;
  accessKeyId: string;
  secretAccessKey: string;
  bucket: string;
  key: string;
  method: 'GET' | 'PUT';
  ttlSeconds: number;
  contentType?: string;
  contentLength?: number;
  now?: Date;
}): Promise<PresignedUrl> {
  const now = params.now ?? new Date();
  const { amzDate, dateStamp } = formatAmzDate(now);
  const region = 'auto';
  const service = 's3';
  const host = `${params.accountId}.r2.cloudflarestorage.com`;
  const canonicalUri = `/${encodeRfc3986(params.bucket)}/${params.key
    .split('/')
    .map(encodeRfc3986)
    .join('/')}`;
  const credentialScope = `${dateStamp}/${region}/${service}/aws4_request`;

  const signedHeadersList = ['host'];
  const canonicalHeadersEntries: Array<[string, string]> = [['host', host]];
  const clientHeaders: Record<string, string> = {};

  if (params.method === 'PUT' && params.contentType) {
    signedHeadersList.push('content-type');
    canonicalHeadersEntries.push(['content-type', params.contentType]);
    clientHeaders['Content-Type'] = params.contentType;
  }
  if (params.method === 'PUT' && typeof params.contentLength === 'number') {
    signedHeadersList.push('content-length');
    canonicalHeadersEntries.push(['content-length', String(params.contentLength)]);
    // Note: browsers forbid setting Content-Length explicitly in fetch,
    // so desktop clients pass it automatically via stream/byte array length.
  }

  signedHeadersList.sort();
  canonicalHeadersEntries.sort((a, b) => a[0].localeCompare(b[0]));

  const canonicalHeaders = canonicalHeadersEntries.map(([k, v]) => `${k}:${v}\n`).join('');
  const signedHeaders = signedHeadersList.join(';');

  const queryParams: Array<[string, string]> = [
    ['X-Amz-Algorithm', 'AWS4-HMAC-SHA256'],
    ['X-Amz-Credential', `${params.accessKeyId}/${credentialScope}`],
    ['X-Amz-Date', amzDate],
    ['X-Amz-Expires', String(Math.min(Math.max(params.ttlSeconds, 60), 3600))],
    ['X-Amz-SignedHeaders', signedHeaders],
  ];
  queryParams.sort((a, b) => a[0].localeCompare(b[0]));
  const canonicalQueryString = queryParams
    .map(([k, v]) => `${encodeRfc3986(k)}=${encodeRfc3986(v)}`)
    .join('&');

  const canonicalRequest = [
    params.method,
    canonicalUri,
    canonicalQueryString,
    canonicalHeaders,
    signedHeaders,
    'UNSIGNED-PAYLOAD',
  ].join('\n');

  const stringToSign = [
    'AWS4-HMAC-SHA256',
    amzDate,
    credentialScope,
    await sha256Hex(canonicalRequest),
  ].join('\n');

  const signingKey = await getSigningKey(params.secretAccessKey, dateStamp, region, service);
  const signature = await hmacSha256Hex(signingKey, stringToSign);

  const url = `https://${host}${canonicalUri}?${canonicalQueryString}&X-Amz-Signature=${signature}`;
  const expiresAt = new Date(now.getTime() + params.ttlSeconds * 1000).toISOString();

  return {
    url,
    method: params.method,
    headers: clientHeaders,
    expiresAt,
  };
}

export class CloudflareR2Storage implements IBlobStorage {
  private readonly env: Env;
  constructor(env: Env) {
    this.env = env;
  }

  private assertPresignSecrets(): { accountId: string; accessKeyId: string; secretAccessKey: string } {
    const accountId = this.env.CF_ACCOUNT_ID;
    const accessKeyId = this.env.R2_ACCESS_KEY_ID;
    const secretAccessKey = this.env.R2_SECRET_ACCESS_KEY;
    if (!accountId || !accessKeyId || !secretAccessKey) {
      throw new Error(
        'Missing R2 presigning secrets (CF_ACCOUNT_ID, R2_ACCESS_KEY_ID, R2_SECRET_ACCESS_KEY)'
      );
    }
    return { accountId, accessKeyId, secretAccessKey };
  }

  createUploadUrl(
    key: string,
    contentLength: number,
    contentType: string,
    ttlSeconds = 600
  ): Promise<PresignedUrl> {
    const creds = this.assertPresignSecrets();
    return signR2PresignedUrl({
      ...creds,
      bucket: this.env.R2_BUCKET_NAME,
      key,
      method: 'PUT',
      ttlSeconds,
      contentType,
      contentLength,
    });
  }

  createDownloadUrl(key: string, ttlSeconds = 600): Promise<PresignedUrl> {
    const creds = this.assertPresignSecrets();
    return signR2PresignedUrl({
      ...creds,
      bucket: this.env.R2_BUCKET_NAME,
      key,
      method: 'GET',
      ttlSeconds,
    });
  }

  async head(key: string): Promise<{ size: number; etag: string; contentType?: string } | null> {
    const obj = await this.env.AUDIO_BUCKET.head(key);
    if (!obj) return null;
    return {
      size: obj.size,
      etag: obj.etag,
      contentType: obj.httpMetadata?.contentType,
    };
  }

  async deletePrefix(prefix: string): Promise<number> {
    let deleted = 0;
    let cursor: string | undefined;
    do {
      const list = await this.env.AUDIO_BUCKET.list({ prefix, cursor, limit: 1000 });
      if (list.objects.length > 0) {
        const keys = list.objects.map((o) => o.key);
        await this.env.AUDIO_BUCKET.delete(keys);
        deleted += keys.length;
      }
      cursor = list.truncated ? list.cursor : undefined;
    } while (cursor);
    return deleted;
  }
}
