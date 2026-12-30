export interface Env {
  DB: D1Database;
  AUDIO_BUCKET: R2Bucket;
  AI: Ai;
  ASSETS: Fetcher;

  // Non-secret vars
  APP_BASE_URL: string;
  R2_BUCKET_NAME: string;
  R2_MAX_FREE_BYTES: string;
  R2_BLOCK_PERCENT: string;
  WORKERS_AI_SAFE_NEURONS_PER_DAY: string;
  DEFAULT_AUDIO_RETENTION_DAYS: string;
  TRASH_RETENTION_DAYS: string;
  ACCESS_LOG_RETENTION_DAYS: string;
  ADMIN_EMAIL: string;
  ALLOW_DEV_AUTH: string;

  // Secrets (set via wrangler secret put / .dev.vars)
  CF_ACCOUNT_ID?: string;
  R2_ACCESS_KEY_ID?: string;
  R2_SECRET_ACCESS_KEY?: string;
  GOOGLE_CLIENT_ID?: string;
  GOOGLE_CLIENT_SECRET?: string;
}

export interface AuthUser {
  id: string;
  email: string;
  display_name: string;
  avatar_url: string | null;
  role: 'admin' | 'user';
}

export type MeetingRole = 'owner' | 'editor' | 'viewer';

export type AppVariables = {
  user: AuthUser;
  sessionHash: string;
};

export interface PresignedUrl {
  url: string;
  method: 'GET' | 'PUT';
  headers: Record<string, string>;
  expiresAt: string;
}

export interface IBlobStorage {
  createUploadUrl(
    key: string,
    contentLength: number,
    contentType: string,
    ttlSeconds: number
  ): Promise<PresignedUrl>;
  createDownloadUrl(key: string, ttlSeconds: number): Promise<PresignedUrl>;
  head(key: string): Promise<{ size: number; etag: string; contentType?: string } | null>;
  deletePrefix(prefix: string): Promise<number>;
}
