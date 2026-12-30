import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api, formatBytes, formatMs } from './api.ts';
import { exportMeetingDocx } from './exportDocx.ts';
import {
  captureLocalPairingFromHash,
  fetchLocalMeetingDetail,
  fetchLocalMeetings,
  isLocalPaired,
  localAudioUrl,
  normalizeViClient,
  retryLocalMeeting,
} from './localBridge.ts';
import type {
  AdminStorageReport,
  DictionaryTerm,
  DirectoryUser,
  MeetingDetail,
  MeetingListItem,
  StorageSummary,
  User,
} from './types.ts';

type NavTab = 'meetings' | 'trash' | 'dictionary' | 'storage';
type DetailTab = 'transcript' | 'analysis' | 'actions' | 'share';
type AudioPlaybackMode = 'both' | 'system' | 'mic';

export default function App() {
  useState(() => captureLocalPairingFromHash());
  const [user, setUser] = useState<User | null>(null);
  const [storage, setStorage] = useState<StorageSummary | null>(null);
  const [googleOauthReady, setGoogleOauthReady] = useState(true);
  const [authChecked, setAuthChecked] = useState(false);

  const [nav, setNav] = useState<NavTab>('meetings');
  const [query, setQuery] = useState('');
  const [items, setItems] = useState<MeetingListItem[]>([]);
  const [loadingList, setLoadingList] = useState(false);

  const [selected, setSelected] = useState<MeetingDetail | null>(null);
  const [detailTab, setDetailTab] = useState<DetailTab>('transcript');

  const [audioMode, setAudioMode] = useState<AudioPlaybackMode>('both');
  const [audioUrls, setAudioUrls] = useState<{ system: string | null; mic: string | null }>({ system: null, mic: null });
  const [audioMenuOpen, setAudioMenuOpen] = useState(false);
  const [currentMs, setCurrentMs] = useState(0);
  const audioRef = useRef<HTMLAudioElement | null>(null);
  const companionAudioRef = useRef<HTMLAudioElement | null>(null);
  const audioMenuRef = useRef<HTMLDivElement | null>(null);
  const pendingAudioSeekRef = useRef<{ time: number; play: boolean } | null>(null);
  const audioUrlsRef = useRef<{ system: string | null; mic: string | null }>({ system: null, mic: null });
  audioUrlsRef.current = audioUrls;

  const [editingSegId, setEditingSegId] = useState<string | null>(null);
  const [editingText, setEditingText] = useState('');
  const [renamingId, setRenamingId] = useState<string | null>(null);
  const [renameTitle, setRenameTitle] = useState('');
  const [savingRename, setSavingRename] = useState(false);
  const [shareEmail, setShareEmail] = useState('');
  const [shareRole, setShareRole] = useState<'viewer' | 'editor'>('viewer');
  const [directoryUsers, setDirectoryUsers] = useState<DirectoryUser[]>([]);
  const [shareDropdownOpen, setShareDropdownOpen] = useState(false);
  const [shareActiveIdx, setShareActiveIdx] = useState(0);
  const [analyzing, setAnalyzing] = useState(false);
  const [tilt, setTilt] = useState<{ rx: number; ry: number }>({ rx: 0, ry: 0 });

  const [dictTerms, setDictTerms] = useState<DictionaryTerm[]>([]);
  const [newTerm, setNewTerm] = useState('');
  const [newHint, setNewHint] = useState('');
  const [adminReport, setAdminReport] = useState<AdminStorageReport | null>(null);

  const [notice, setNotice] = useState<{ kind: 'ok' | 'warn' | 'error'; text: string } | null>(null);

  const loadSession = useCallback(async () => {
    try {
      const me = await api.me();
      setUser(me.user);
      setStorage(me.storage_summary);
      if (me.google_oauth_configured !== undefined) setGoogleOauthReady(me.google_oauth_configured);
    } catch {
      setUser(null);
    } finally {
      setAuthChecked(true);
    }
  }, []);

  useEffect(() => {
    void loadSession();
  }, [loadSession]);

  const loadMeetings = useCallback(async (silent = false) => {
    if (!user) return;
    if (!silent) setLoadingList(true);
    try {
      const [cloudData, localItems] = await Promise.all([
        api.meetings(query, nav === 'trash'),
        nav === 'meetings' ? fetchLocalMeetings() : Promise.resolve([]),
      ]);

      if (nav !== 'meetings' || localItems.length === 0) {
        setItems(cloudData.items);
        return;
      }

      const normQ = normalizeViClient(query);
      const filteredLocal = normQ
        ? localItems.filter((m) =>
            normalizeViClient(`${m.title} ${m.summary_short ?? ''} ${m.local_label ?? ''}`).includes(normQ)
          )
        : localItems;

      const byId = new Map<string, MeetingListItem>();
      for (const cm of cloudData.items) byId.set(cm.id, cm);

      for (const lm of filteredLocal) {
        const existing = byId.get(lm.id);
        if (!existing) {
          byId.set(lm.id, { ...lm, local_only: true });
        } else if (existing.status === 'uploading') {
          byId.set(lm.id, {
            ...existing,
            local_only: false,
            local_stage: lm.local_stage,
            local_label: lm.local_label,
            local_percent: lm.local_percent,
            local_error: lm.local_error,
            has_local_audio: lm.has_local_audio,
            cloud_audio_uploaded: lm.cloud_audio_uploaded,
            total_bytes: Math.max(existing.total_bytes, lm.total_bytes),
            audio_count: Math.max(existing.audio_count, lm.audio_count),
            summary_short: existing.summary_short ?? lm.summary_short,
          });
        }
      }

      const merged = [...byId.values()].sort((a, b) =>
        (b.started_at || b.meeting_date).localeCompare(a.started_at || a.meeting_date)
      );
      setItems(merged);
    } catch (err) {
      if (!silent) setNotice({ kind: 'error', text: (err as Error).message });
    } finally {
      if (!silent) setLoadingList(false);
    }
  }, [user, query, nav]);

  useEffect(() => {
    if (nav === 'meetings' || nav === 'trash') {
      const t = setTimeout(() => void loadMeetings(), 200);
      return () => clearTimeout(t);
    }
    if (nav === 'dictionary' && user) {
      void api.dictionary().then((d) => setDictTerms(d.items)).catch((e) => setNotice({ kind: 'error', text: e.message }));
    }
    if (nav === 'storage' && user?.role === 'admin') {
      void api.adminStorage().then(setAdminReport).catch((e) => setNotice({ kind: 'error', text: e.message }));
    }
    return undefined;
  }, [nav, user, loadMeetings]);

  const openMeeting = useCallback(async (id: string, preserveTab = false) => {
    setNotice(null);
    if (!preserveTab) {
      companionAudioRef.current?.pause();
      setAudioUrls({ system: null, mic: null });
      setAudioMode('both');
      setAudioMenuOpen(false);
      setRenamingId(null);
      setCurrentMs(0);
    }
    try {
      const [cloud, local] = await Promise.all([
        api.meetingDetail(id).catch(() => null),
        fetchLocalMeetingDetail(id),
      ]);

      let detail: MeetingDetail | null = null;
      if (cloud && cloud.meeting.status === 'ready') {
        detail = cloud;
      } else if (local) {
        const mergedAssets = new Map<string, MeetingDetail['assets'][number]>();
        for (const a of cloud?.assets ?? []) mergedAssets.set(a.kind, a);
        for (const a of local.assets) {
          if (!mergedAssets.has(a.kind)) mergedAssets.set(a.kind, a);
        }
        const useCloudSegs = (cloud?.segments.length ?? 0) > local.segments.length;
        detail = {
          meeting: {
            ...(cloud?.meeting ?? local.meeting),
            status: cloud ? cloud.meeting.status : local.meeting.status,
            analysis: cloud?.meeting.analysis ?? local.meeting.analysis,
            summary_short: cloud?.meeting.summary_short ?? local.meeting.summary_short,
            local_only: !cloud,
            local_stage: local.meeting.local_stage,
            local_label: local.meeting.local_label,
            local_percent: local.meeting.local_percent,
            local_error: local.meeting.local_error,
            has_local_audio: local.assets.some((a) => a.kind.startsWith('audio_')),
            cloud_audio_uploaded: local.meeting.cloud_audio_uploaded,
          },
          speakers: useCloudSegs ? cloud!.speakers : local.speakers,
          segments: useCloudSegs ? cloud!.segments : local.segments,
          action_items: (cloud?.action_items.length ?? 0) > 0 ? cloud!.action_items : local.action_items,
          assets: [...mergedAssets.values()],
          permissions: cloud?.permissions ?? [],
        };
      } else if (cloud) {
        detail = cloud;
      }

      if (!detail) {
        if (!preserveTab) setNotice({ kind: 'error', text: 'Không tìm thấy cuộc họp.' });
        return;
      }

      setSelected(detail);
      if (!preserveTab) setDetailTab('transcript');

      const hasLocalSys = local?.assets.some((a) => a.kind === 'audio_system') ?? false;
      const hasLocalMic = local?.assets.some((a) => a.kind === 'audio_mic') ?? false;
      const cloudHasSys = cloud?.assets.some((a) => a.kind === 'audio_system') ?? false;
      const cloudHasMic = cloud?.assets.some((a) => a.kind === 'audio_mic') ?? false;

      const sysUrl = hasLocalSys
        ? localAudioUrl(id, 'system')
        : cloudHasSys
          ? (await api.audioUrl(id, 'system')).url
          : null;
      const micUrl = hasLocalMic
        ? localAudioUrl(id, 'mic')
        : cloudHasMic
          ? (await api.audioUrl(id, 'mic')).url
          : null;

      const prev = audioUrlsRef.current;
      const changed = prev.system !== sysUrl || prev.mic !== micUrl;
      if (!preserveTab || changed) {
        if (preserveTab && audioRef.current && (prev.system || prev.mic)) {
          pendingAudioSeekRef.current = {
            time: audioRef.current.currentTime || 0,
            play: !audioRef.current.paused,
          };
        }
        setAudioUrls({ system: sysUrl, mic: micUrl });
        if (!preserveTab) {
          setAudioMode(sysUrl && micUrl ? 'both' : sysUrl ? 'system' : 'mic');
        }
      }
    } catch (err) {
      if (!preserveTab) setNotice({ kind: 'error', text: (err as Error).message });
    }
  }, []);

  // Visibility-aware auto-refresh while a meeting is processing/syncing locally or on cloud,
  // plus zero-cloud-cost loopback check on the recording PC so new recordings pop up immediately.
  useEffect(() => {
    const selectedSyncing = selected?.meeting.status === 'uploading' || selected?.meeting.status === 'local_syncing';
    const listHasSyncing = !selected && items.some((m) => m.status === 'uploading' || m.status === 'local_syncing');
    const watchLocalIdle = !selected && nav === 'meetings' && Boolean(user) && isLocalPaired();
    if (!selectedSyncing && !listHasSyncing && !watchLocalIdle) return undefined;

    const intervalMs = selectedSyncing ? 3500 : listHasSyncing ? 4500 : 5000;
    const poll = () => {
      if (document.hidden) return;
      if (selectedSyncing && selected) {
        void openMeeting(selected.meeting.id, true);
      } else if (listHasSyncing) {
        void loadMeetings(true);
      } else if (watchLocalIdle) {
        void fetchLocalMeetings().then((loc) => {
          if (loc.length > 0) void loadMeetings(true);
        });
      }
    };
    const timer = setInterval(poll, intervalMs);
    const onVisible = () => { if (!document.hidden) poll(); };
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisible);
    };
  }, [selected, items, nav, user, openMeeting, loadMeetings]);

  const hasDualAudio = Boolean(audioUrls.system && audioUrls.mic);
  const effectiveAudioMode: AudioPlaybackMode = hasDualAudio
    ? audioMode
    : audioUrls.system
      ? 'system'
      : audioUrls.mic
        ? 'mic'
        : 'both';
  const primaryAudioSrc =
    effectiveAudioMode === 'mic' ? audioUrls.mic : (audioUrls.system ?? audioUrls.mic);
  const companionAudioSrc =
    effectiveAudioMode === 'both' && hasDualAudio ? audioUrls.mic : null;

  const syncCompanionAudio = useCallback((forceSeek = false) => {
    const primary = audioRef.current;
    const companion = companionAudioRef.current;
    if (!primary || !companion) return;
    if (effectiveAudioMode !== 'both' || !companionAudioSrc) {
      if (!companion.paused) companion.pause();
      return;
    }

    companion.volume = primary.volume;
    companion.muted = primary.muted;
    companion.playbackRate = primary.playbackRate;

    const targetTime = primary.currentTime;
    const compDur = companion.duration;
    if (Number.isFinite(compDur) && compDur > 0 && targetTime >= compDur - 0.05) {
      if (!companion.paused) companion.pause();
      return;
    }

    if (forceSeek || Math.abs(companion.currentTime - targetTime) > 0.25) {
      try {
        companion.currentTime = targetTime;
      } catch {
        /* wait until companion metadata loads */
      }
    }

    if (primary.paused || primary.ended) {
      if (!companion.paused) companion.pause();
    } else if (companion.paused) {
      void companion.play().catch(() => undefined);
    }
  }, [effectiveAudioMode, companionAudioSrc]);

  useEffect(() => {
    if (!audioMenuOpen) return undefined;
    const onDocDown = (e: MouseEvent) => {
      if (audioMenuRef.current && !audioMenuRef.current.contains(e.target as Node)) {
        setAudioMenuOpen(false);
      }
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setAudioMenuOpen(false);
    };
    document.addEventListener('mousedown', onDocDown);
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('mousedown', onDocDown);
      document.removeEventListener('keydown', onKey);
    };
  }, [audioMenuOpen]);

  useEffect(() => {
    syncCompanionAudio(true);
  }, [effectiveAudioMode, companionAudioSrc, syncCompanionAudio]);

  const switchAudioMode = (nextMode: AudioPlaybackMode) => {
    setAudioMenuOpen(false);
    if (nextMode === effectiveAudioMode) return;
    const primary = audioRef.current;
    const nextPrimarySrc = nextMode === 'mic' ? audioUrls.mic : (audioUrls.system ?? audioUrls.mic);
    if (primary && nextPrimarySrc !== primaryAudioSrc) {
      pendingAudioSeekRef.current = {
        time: primary.currentTime || 0,
        play: !primary.paused,
      };
    }
    if (nextMode !== 'both') {
      companionAudioRef.current?.pause();
    }
    setAudioMode(nextMode);
  };

  const seekToMs = (ms: number) => {
    setCurrentMs(ms);
    if (audioRef.current) {
      audioRef.current.currentTime = ms / 1000;
      void audioRef.current.play().catch(() => undefined);
      syncCompanionAudio(true);
    }
  };

  const speakerMap = useMemo(() => {
    const m = new Map<string, string>();
    for (const s of selected?.speakers ?? []) {
      m.set(s.id, s.display_name);
    }
    return m;
  }, [selected]);

  const isLocalOnly = Boolean(selected?.meeting.local_only || selected?.meeting.status === 'local_syncing');
  const isSyncingNow = selected?.meeting.status === 'uploading' || selected?.meeting.status === 'local_syncing';
  const canEdit = !isLocalOnly && (selected?.meeting.my_role === 'owner' || selected?.meeting.my_role === 'editor');
  const isOwner = !isLocalOnly && selected?.meeting.my_role === 'owner';

  const startRename = (id: string, currentTitle: string) => {
    setRenamingId(id);
    setRenameTitle(currentTitle);
  };

  const cancelRename = () => {
    setRenamingId(null);
    setRenameTitle('');
  };

  const submitRename = async (id: string, currentTitle: string) => {
    const nextTitle = renameTitle.trim();
    if (!nextTitle) {
      setNotice({ kind: 'warn', text: 'Tên cuộc họp không được để trống.' });
      return;
    }
    if (nextTitle === currentTitle) {
      cancelRename();
      return;
    }
    setSavingRename(true);
    try {
      const res = await api.renameMeeting(id, nextTitle);
      setItems((prev) => prev.map((m) => (m.id === id ? { ...m, title: res.title } : m)));
      setSelected((prev) =>
        prev && prev.meeting.id === id
          ? { ...prev, meeting: { ...prev.meeting, title: res.title } }
          : prev
      );
      cancelRename();
      setNotice({ kind: 'ok', text: 'Đã đổi tên cuộc họp.' });
    } catch (err) {
      setNotice({ kind: 'error', text: (err as Error).message });
    } finally {
      setSavingRename(false);
    }
  };

  useEffect(() => {
    if (!user || detailTab !== 'share' || !isOwner) return;
    let active = true;
    api.userDirectory()
      .then((res) => { if (active) setDirectoryUsers(res.items); })
      .catch(() => { /* ignore directory fetch failure */ });
    return () => { active = false; };
  }, [user, detailTab, isOwner, selected?.meeting.id]);

  const shareSuggestions = useMemo(() => {
    const sharedUserIds = new Set(
      (selected?.permissions ?? [])
        .filter((p) => p.principal_type === 'user')
        .map((p) => p.principal_id)
    );
    const available = directoryUsers.filter((u) => !sharedUserIds.has(u.id));
    const qNorm = normalizeViClient(shareEmail.trim());
    if (!qNorm) return available;
    return available.filter(
      (u) =>
        u.email.toLowerCase().includes(qNorm) ||
        normalizeViClient(u.display_name).includes(qNorm)
    );
  }, [directoryUsers, selected?.permissions, shareEmail]);

  useEffect(() => {
    setShareActiveIdx(0);
  }, [shareEmail, shareSuggestions.length]);

  const saveSegmentText = async (segmentId: string) => {
    if (!selected) return;
    try {
      await api.patchTranscript(selected.meeting.id, {
        update_segments: [{ segment_id: segmentId, text: editingText.trim(), is_uncertain: false }],
      });
      setEditingSegId(null);
      await openMeeting(selected.meeting.id);
      setNotice({ kind: 'ok', text: 'Đã lưu chỉnh sửa.' });
    } catch (err) {
      setNotice({ kind: 'error', text: (err as Error).message });
    }
  };

  const renameSpeaker = async (speakerId: string, currentName: string) => {
    if (!selected) return;
    const next = window.prompt('Nhập tên mới cho người nói:', currentName)?.trim();
    if (!next || next === currentName) return;
    await api.patchTranscript(selected.meeting.id, {
      rename_speakers: [{ speaker_id: speakerId, display_name: next }],
    });
    await openMeeting(selected.meeting.id);
  };

  const mergeSpeaker = async (fromId: string, toId: string) => {
    if (!selected || !toId || fromId === toId) return;
    await api.patchTranscript(selected.meeting.id, {
      merge_speakers: [{ from_speaker_id: fromId, to_speaker_id: toId }],
    });
    await openMeeting(selected.meeting.id);
  };

  const splitSegmentToNewSpeaker = async (segmentId: string) => {
    if (!selected) return;
    const name = window.prompt('Tên người nói mới cho đoạn này:', 'Người mới')?.trim();
    if (!name) return;
    await api.patchTranscript(selected.meeting.id, {
      split_segment_to_new_speaker: { segment_id: segmentId, new_display_name: name },
    });
    await openMeeting(selected.meeting.id);
  };

  const ambientStage = (
    <div className="ambient-bg" aria-hidden="true">
      <div className="orb orb-1" />
      <div className="orb orb-2" />
      <div className="orb orb-3" />
      <div className="ambient-grid" />
    </div>
  );

  if (!authChecked) {
    return (
      <>
        {ambientStage}
        <div className="login-shell"><p className="meta">Đang tải...</p></div>
      </>
    );
  }

  if (!user) {
    return (
      <>
        {ambientStage}
        <div className="login-shell">
          <div
            className="login-card"
            style={{
              transform: `rotateX(${tilt.rx}deg) rotateY(${tilt.ry}deg)`,
            }}
            onMouseMove={(e) => {
              const rect = e.currentTarget.getBoundingClientRect();
              const x = (e.clientX - rect.left) / rect.width - 0.5;
              const y = (e.clientY - rect.top) / rect.height - 0.5;
              setTilt({ rx: -y * 10, ry: x * 12 });
            }}
            onMouseLeave={() => setTilt({ rx: 0, ry: 0 })}
          >
            <div className="hero-orb-3d" aria-hidden="true">
              <div className="hero-ring hero-ring-1" />
              <div className="hero-ring hero-ring-2" />
              <div className="hero-sphere" />
            </div>
            <h1>Sổ Họp</h1>
            <p>Xem lại ghi chép, nghe đồng bộ và quản{'\u00A0'}lý công{'\u00A0'}việc sau mỗi cuộc họp.</p>
            <div className="login-cta-wrap">
              {googleOauthReady ? (
                <a
                  href="/api/auth/google/start?client=web"
                  className="btn-primary-link"
                >
                  Đăng nhập bằng Google
                </a>
              ) : (
                <div className="banner warn" style={{ marginBottom: 0, textAlign: 'left', fontSize: '0.86rem' }}>
                  Để đăng nhập nhanh trên máy tính, hãy mở ứng dụng <strong>Sổ Họp</strong> ở khay hệ thống và chọn <strong>Mở trang web (đã đăng nhập)</strong>.
                </div>
              )}
            </div>
          </div>
        </div>
      </>
    );
  }

  const pct = storage ? Math.min(100, storage.percentUsed) : 0;
  const barClass = pct >= 90 ? 'critical' : pct >= 70 ? 'warn' : '';

  return (
    <>
      {ambientStage}
      <div className="app-shell">
        <aside className="sidebar">
          <div className="brand">
            <span className="brand-dot" aria-hidden="true" />
            <span>Sổ Họp</span>
          </div>
        <nav className="nav">
          <button className={nav === 'meetings' ? 'active' : ''} onClick={() => { setNav('meetings'); setSelected(null); }}>
            Cuộc họp
          </button>
          <button className={nav === 'trash' ? 'active' : ''} onClick={() => { setNav('trash'); setSelected(null); }}>
            Thùng rác
          </button>
          <button className={nav === 'dictionary' ? 'active' : ''} onClick={() => { setNav('dictionary'); setSelected(null); }}>
            Từ điển riêng
          </button>
          {user.role === 'admin' && (
            <button className={nav === 'storage' ? 'active' : ''} onClick={() => { setNav('storage'); setSelected(null); }}>
              Dung lượng
            </button>
          )}
        </nav>

        {storage && (
          <div className="storage-box">
            <div style={{ display: 'flex', justifyContent: 'space-between' }}>
              <span>Dung lượng lưu trữ</span>
              <strong>{pct.toFixed(0)}%</strong>
            </div>
            <div className="storage-bar">
              <div className={barClass} style={{ width: `${pct}%` }} />
            </div>
            <div className="meta">
              {formatBytes(storage.usedBytes)} / {formatBytes(storage.maxBytes)}
            </div>
            {pct >= 70 && (
              <div className="meta" style={{ color: pct >= 90 ? 'var(--danger)' : 'var(--warn)', marginTop: 4 }}>
                {pct >= 90 ? 'Sắp đầy, hãy xóa bớt âm thanh cũ.' : 'Đã dùng hơn 70% dung lượng.'}
              </div>
            )}
          </div>
        )}

        <div className="user-row">
          <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
            {user.display_name}
          </span>
          <button onClick={() => void api.logout().then(() => setUser(null))}>Thoát</button>
        </div>
      </aside>

      <main className="main">
        {notice && (
          <div className={`banner ${notice.kind}`} style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
            <span>{notice.text}</span>
            <button style={{ padding: '0.15rem 0.45rem' }} onClick={() => setNotice(null)}>Đóng</button>
          </div>
        )}

        {selected ? (
          <div>
            <div className="toolbar no-print" style={{ marginTop: 0, marginBottom: '0.75rem' }}>
              <button onClick={() => { setSelected(null); void loadMeetings(); }}>← Quay lại</button>
              <button onClick={() => void exportMeetingDocx(selected)}>Xuất Word</button>
              <button onClick={() => window.print()}>Xuất PDF</button>
              {isOwner && selected.assets.some((a) => a.kind.startsWith('audio_')) && (
                <button
                  className="danger"
                  onClick={async () => {
                    if (!window.confirm('Xóa file âm thanh nhưng vẫn giữ toàn bộ văn bản và tóm tắt?')) return;
                    await api.purgeAudio(selected.meeting.id);
                    await openMeeting(selected.meeting.id);
                    void loadSession();
                    setNotice({ kind: 'ok', text: 'Đã xóa file âm thanh, văn bản vẫn được giữ nguyên.' });
                  }}
                >
                  Xóa âm thanh (giữ văn bản)
                </button>
              )}
              {isOwner && !selected.meeting.deleted_at && (
                <button
                  className="danger"
                  onClick={async () => {
                    if (!window.confirm('Chuyển cuộc họp này vào thùng rác?')) return;
                    await api.deleteMeeting(selected.meeting.id, false);
                    setSelected(null);
                    void loadMeetings();
                  }}
                >
                  Bỏ vào thùng rác
                </button>
              )}
              {isOwner && selected.meeting.deleted_at && (
                <>
                  <button onClick={async () => { await api.restoreMeeting(selected.meeting.id); await openMeeting(selected.meeting.id); }}>
                    Khôi phục
                  </button>
                  <button
                    className="danger"
                    onClick={async () => {
                      if (!window.confirm('Xóa vĩnh viễn toàn bộ dữ liệu và âm thanh? Không thể hoàn tác.')) return;
                      await api.deleteMeeting(selected.meeting.id, true);
                      setSelected(null);
                      void loadMeetings();
                      void loadSession();
                    }}
                  >
                    Xóa vĩnh viễn
                  </button>
                </>
              )}
            </div>

            <div className="card meeting-header-card">
              {renamingId === selected.meeting.id ? (
                <form
                  className="rename-inline-form no-print"
                  onSubmit={(e) => {
                    e.preventDefault();
                    void submitRename(selected.meeting.id, selected.meeting.title);
                  }}
                >
                  <input
                    autoFocus
                    maxLength={200}
                    value={renameTitle}
                    onChange={(e) => setRenameTitle(e.target.value)}
                    onKeyDown={(e) => { if (e.key === 'Escape') cancelRename(); }}
                    placeholder="Nhập tên cuộc họp..."
                    style={{ flex: 1, minWidth: 200 }}
                  />
                  <button className="primary" type="submit" disabled={savingRename}>
                    {savingRename ? 'Đang lưu...' : 'Lưu'}
                  </button>
                  <button type="button" onClick={cancelRename} disabled={savingRename}>Hủy</button>
                </form>
              ) : (
                <div className="meeting-title-row">
                  <h2 style={{ margin: 0 }}>
                    {selected.meeting.title}
                    {isSyncingNow && (
                      <span className="badge local">
                        {selected.meeting.local_percent !== undefined
                          ? `Trên máy • ${selected.meeting.local_percent}%`
                          : 'Đang đồng bộ...'}
                      </span>
                    )}
                    {selected.meeting.is_confidential === 1 && <span className="badge private">Họp mật</span>}
                  </h2>
                  {canEdit && !selected.meeting.deleted_at && (
                    <button
                      type="button"
                      className="btn-subtle no-print"
                      onClick={() => startRename(selected.meeting.id, selected.meeting.title)}
                    >
                      Đổi tên
                    </button>
                  )}
                </div>
              )}
              <div className="meta">
                {selected.meeting.meeting_date} • {formatMs(selected.meeting.duration_ms)}
                {selected.meeting.has_local_audio && isSyncingNow && ' • Sẵn sàng nghe ngay từ máy tính này'}
                {selected.meeting.audio_delete_after && ` • Tự xóa âm thanh sau ${selected.meeting.audio_delete_after.slice(0, 10)}`}
              </div>

              {isSyncingNow && (
                <div className="no-print" style={{ marginTop: '0.65rem' }}>
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '0.5rem', flexWrap: 'wrap' }}>
                    <span className="meta" style={{ color: '#bae6fd' }}>
                      {selected.meeting.local_label ?? 'Đang xử lý và đồng bộ ngầm lên máy chủ...'}
                    </span>
                    {(selected.meeting.local_stage === 'retry_needed' || selected.meeting.local_stage === 'deferred_battery') && (
                      <button
                        style={{ padding: '0.25rem 0.65rem', fontSize: '0.8rem' }}
                        onClick={async () => {
                          const ok = await retryLocalMeeting(selected.meeting.id);
                          setNotice({
                            kind: ok ? 'ok' : 'warn',
                            text: ok ? 'Đã gửi yêu cầu xử lý và đồng bộ lại.' : 'Không kết nối được với ứng dụng trên máy.',
                          });
                        }}
                      >
                        Thử đồng bộ lại
                      </button>
                    )}
                  </div>
                  {selected.meeting.local_percent !== undefined && (
                    <div className="sync-bar">
                      <div style={{ width: `${Math.max(4, Math.min(100, selected.meeting.local_percent))}%` }} />
                    </div>
                  )}
                </div>
              )}

              {(selected.assets.some((a) => a.kind.startsWith('audio_'))) && (
                <div className="audio-panel no-print" style={{ marginTop: '0.85rem' }}>
                  <div className="audio-row">
                    {primaryAudioSrc && (
                      <audio
                        ref={audioRef}
                        controls
                        src={primaryAudioSrc}
                        onLoadedMetadata={(e) => {
                          const pending = pendingAudioSeekRef.current;
                          if (pending) {
                            pendingAudioSeekRef.current = null;
                            const el = e.currentTarget;
                            const maxT = Number.isFinite(el.duration) && el.duration > 0 ? Math.max(0, el.duration - 0.05) : pending.time;
                            el.currentTime = Math.min(pending.time, maxT);
                            if (pending.play) void el.play().catch(() => undefined);
                          }
                          syncCompanionAudio(true);
                        }}
                        onPlay={() => syncCompanionAudio(true)}
                        onPlaying={() => syncCompanionAudio(false)}
                        onPause={() => companionAudioRef.current?.pause()}
                        onWaiting={() => companionAudioRef.current?.pause()}
                        onEnded={() => companionAudioRef.current?.pause()}
                        onSeeking={() => syncCompanionAudio(true)}
                        onSeeked={() => syncCompanionAudio(true)}
                        onRateChange={() => syncCompanionAudio(false)}
                        onVolumeChange={() => syncCompanionAudio(false)}
                        onTimeUpdate={(e) => {
                          setCurrentMs(Math.floor(e.currentTarget.currentTime * 1000));
                          syncCompanionAudio(false);
                        }}
                      />
                    )}
                    {companionAudioSrc && (
                      <audio
                        ref={companionAudioRef}
                        src={companionAudioSrc}
                        preload="auto"
                        style={{ display: 'none' }}
                        onLoadedMetadata={() => syncCompanionAudio(true)}
                        onCanPlay={() => syncCompanionAudio(false)}
                      />
                    )}
                    {hasDualAudio && (
                      <div className="audio-opt-wrap" ref={audioMenuRef}>
                        <button
                          type="button"
                          className={`audio-opt-btn ${effectiveAudioMode !== 'both' ? 'filtered' : ''}`}
                          aria-haspopup="menu"
                          aria-expanded={audioMenuOpen}
                          onClick={() => setAudioMenuOpen((open) => !open)}
                        >
                          {effectiveAudioMode === 'both'
                            ? 'Tùy chọn ▾'
                            : effectiveAudioMode === 'system'
                              ? 'Chỉ người khác ▾'
                              : 'Chỉ micro của tôi ▾'}
                        </button>
                        {audioMenuOpen && (
                          <div className="audio-opt-menu" role="menu" aria-label="Chọn kênh phát âm thanh">
                            <div className="audio-opt-heading">Kênh phát âm thanh</div>
                            {([
                              ['both', 'Cả tôi và người khác'],
                              ['system', 'Chỉ người khác'],
                              ['mic', 'Chỉ micro của tôi'],
                            ] as const).map(([mode, label]) => (
                              <button
                                key={mode}
                                type="button"
                                role="menuitemradio"
                                aria-checked={effectiveAudioMode === mode}
                                className={`audio-opt-item ${effectiveAudioMode === mode ? 'active' : ''}`}
                                onClick={() => switchAudioMode(mode)}
                              >
                                <span className="audio-opt-check" aria-hidden="true">
                                  {effectiveAudioMode === mode ? '✓' : ''}
                                </span>
                                <span>{label}</span>
                              </button>
                            ))}
                          </div>
                        )}
                      </div>
                    )}
                  </div>
                </div>
              )}
            </div>

            <div className="tabs no-print">
              <button className={detailTab === 'transcript' ? 'active' : ''} onClick={() => setDetailTab('transcript')}>
                Nội dung chi tiết
              </button>
              <button className={detailTab === 'analysis' ? 'active' : ''} onClick={() => setDetailTab('analysis')}>
                Phân tích
              </button>
              <button className={detailTab === 'actions' ? 'active' : ''} onClick={() => setDetailTab('actions')}>
                Công việc ({selected.action_items.length})
              </button>
              {isOwner && (
                <button className={detailTab === 'share' ? 'active' : ''} onClick={() => setDetailTab('share')}>
                  Chia sẻ
                </button>
              )}
            </div>

            {detailTab === 'transcript' && (
              <div className="card">
                {canEdit && selected.speakers.length > 0 && (
                  <div className="no-print" style={{ display: 'flex', gap: '0.5rem', flexWrap: 'wrap', marginBottom: '0.75rem' }}>
                    {selected.speakers.map((s) => (
                      <div key={s.id} style={{ display: 'flex', gap: 4, alignItems: 'center', border: '1px solid var(--border)', borderRadius: 8, padding: '0.25rem 0.5rem' }}>
                        <span style={{ fontSize: '0.84rem' }}>{s.display_name}</span>
                        <button style={{ padding: '0.15rem 0.4rem', fontSize: '0.75rem' }} onClick={() => void renameSpeaker(s.id, s.display_name)}>
                          Đổi tên
                        </button>
                        {selected.speakers.length > 1 && (
                          <select
                            defaultValue=""
                            style={{ padding: '0.15rem 0.35rem', fontSize: '0.75rem' }}
                            onChange={(e) => {
                              if (e.target.value) void mergeSpeaker(s.id, e.target.value);
                              e.target.value = '';
                            }}
                          >
                            <option value="">Gộp vào...</option>
                            {selected.speakers.filter((o) => o.id !== s.id).map((o) => (
                              <option key={o.id} value={o.id}>{o.display_name}</option>
                            ))}
                          </select>
                        )}
                      </div>
                    ))}
                  </div>
                )}

                {selected.segments.length === 0 ? (
                  <div className="empty-state">
                    {isSyncingNow
                      ? (selected.meeting.local_label ?? 'Cuộc họp đang được xử lý âm thanh và tạo bản ghi chép, trang sẽ tự cập nhật khi xong...')
                      : 'Chưa có nội dung ghi chép cho cuộc họp này.'}
                  </div>
                ) : (
                  selected.segments.map((seg) => {
                    const isActive = currentMs >= seg.start_ms && currentMs <= seg.end_ms;
                    const who = (seg.speaker_id && speakerMap.get(seg.speaker_id)) || (seg.channel === 'mic' ? 'Tôi' : 'Người nói');
                    return (
                      <div
                        key={seg.id}
                        className={`seg-row ${isActive ? 'active' : ''} ${seg.is_uncertain ? 'uncertain' : ''}`}
                      >
                        <button className="seg-time" onClick={() => seekToMs(seg.start_ms)}>
                          {formatMs(seg.start_ms)}
                        </button>
                        <div>
                          <div style={{ fontSize: '0.82rem', fontWeight: 600 }}>
                            {who}
                            {seg.is_uncertain === 1 && <span className="badge uncertain">Cần nghe lại</span>}
                            {seg.is_bookmarked === 1 && <span className="badge">Đã đánh dấu</span>}
                          </div>
                          {editingSegId === seg.id ? (
                            <div style={{ display: 'flex', flexDirection: 'column', gap: 6, marginTop: 4 }}>
                              <textarea rows={2} value={editingText} onChange={(e) => setEditingText(e.target.value)} />
                              <div className="seg-actions">
                                <button className="primary" onClick={() => void saveSegmentText(seg.id)}>Lưu</button>
                                <button onClick={() => setEditingSegId(null)}>Hủy</button>
                              </div>
                            </div>
                          ) : (
                            <p style={{ margin: '0.15rem 0 0' }}>{seg.text}</p>
                          )}
                          {canEdit && editingSegId !== seg.id && (
                            <div className="seg-actions no-print">
                              <button onClick={() => { setEditingSegId(seg.id); setEditingText(seg.text); }}>Sửa</button>
                              <button onClick={() => void splitSegmentToNewSpeaker(seg.id)}>Tách người nói</button>
                            </div>
                          )}
                        </div>
                      </div>
                    );
                  })
                )}
              </div>
            )}

            {detailTab === 'analysis' && (
              <div className="card">
                {canEdit && selected.segments.length > 0 && (
                  <div className="no-print" style={{ display: 'flex', justifyContent: 'flex-end', marginBottom: '0.6rem' }}>
                    <button
                      className="primary"
                      disabled={analyzing}
                      onClick={async () => {
                        setAnalyzing(true);
                        setNotice(null);
                        try {
                          await api.analyzeMeeting(selected.meeting.id);
                          await openMeeting(selected.meeting.id);
                          setDetailTab('analysis');
                          setNotice({ kind: 'ok', text: 'Đã phân tích xong nội dung cuộc họp.' });
                        } catch (err) {
                          setNotice({ kind: 'error', text: (err as Error).message });
                        } finally {
                          setAnalyzing(false);
                        }
                      }}
                    >
                      {analyzing ? 'Đang phân tích...' : selected.meeting.analysis ? 'Phân tích lại' : 'Phân tích cuộc họp'}
                    </button>
                  </div>
                )}
                {!selected.meeting.analysis ? (
                  <div className="empty-state">
                    {isSyncingNow
                      ? 'Cuộc họp đang được xử lý và tạo bản phân tích, trang sẽ tự cập nhật ngay khi xong...'
                      : selected.segments.length > 0
                        ? 'Chưa có bản phân tích. Bấm nút "Phân tích cuộc họp" ở góc trên để tạo tóm tắt, quyết định và công việc.'
                        : 'Cuộc họp này chưa có nội dung lời nói để phân tích.'}
                  </div>
                ) : (
                  <>
                    <h3>Mục đích</h3>
                    <p>{selected.meeting.analysis.purpose}</p>

                    {selected.meeting.analysis.key_conclusions.length > 0 && (
                      <>
                        <h3>Kết luận chính</h3>
                        <ul>
                          {selected.meeting.analysis.key_conclusions.map((c, i) => (
                            <li key={i}>
                              <button className="seg-time" onClick={() => { setDetailTab('transcript'); seekToMs(c.evidence_start_ms); }}>
                                [{c.evidence_end_ms > c.evidence_start_ms + 1000 ? `${formatMs(c.evidence_start_ms)}–${formatMs(c.evidence_end_ms)}` : formatMs(c.evidence_start_ms)}]
                              </button>{' '}
                              {c.text}
                            </li>
                          ))}
                        </ul>
                      </>
                    )}

                    {selected.meeting.analysis.topics.map((t, idx) => (
                      <div key={idx} style={{ borderTop: '1px solid var(--border)', paddingTop: '0.75rem', marginTop: '0.75rem' }}>
                        <h4 style={{ margin: '0 0 0.4rem' }}>{t.title}</h4>
                        {t.discussion.length > 0 && <ul>{t.discussion.map((d, i) => <li key={i}>{d}</li>)}</ul>}
                        {t.decisions.map((d, i) => (
                          <p key={i} style={{ margin: '0.25rem 0' }}>
                            <strong>Quyết định:</strong>{' '}
                            <button className="seg-time" onClick={() => { setDetailTab('transcript'); seekToMs(d.evidence_start_ms); }}>
                              [{d.evidence_end_ms > d.evidence_start_ms + 1000 ? `${formatMs(d.evidence_start_ms)}–${formatMs(d.evidence_end_ms)}` : formatMs(d.evidence_start_ms)}]
                            </button>{' '}
                            {d.text}
                          </p>
                        ))}
                        {t.unresolved.map((u, i) => (
                          <p key={i} className="meta" style={{ margin: '0.2rem 0' }}>Chưa thống nhất: {u}</p>
                        ))}
                      </div>
                    ))}

                    {selected.meeting.analysis.open_questions.length > 0 && (
                      <>
                        <h3>Câu hỏi còn mở</h3>
                        <ul>{selected.meeting.analysis.open_questions.map((q, i) => <li key={i}>{q}</li>)}</ul>
                      </>
                    )}

                    {selected.meeting.analysis.risks_and_blockers.length > 0 && (
                      <>
                        <h3>Rủi ro & vướng mắc</h3>
                        <ul>{selected.meeting.analysis.risks_and_blockers.map((r, i) => <li key={i}>{r}</li>)}</ul>
                      </>
                    )}

                    <p className="meta" style={{ marginTop: '1rem' }}>
                      Lịch họp tiếp theo: {selected.meeting.analysis.next_meeting.date_iso
                        ? `${selected.meeting.analysis.next_meeting.date_iso} (${selected.meeting.analysis.next_meeting.date_text_raw})`
                        : selected.meeting.analysis.next_meeting.date_text_raw}
                    </p>
                  </>
                )}
              </div>
            )}

            {detailTab === 'actions' && (
              <div className="card" style={{ overflowX: 'auto' }}>
                {selected.action_items.length === 0 ? (
                  <div className="empty-state">Không có công việc nào được giao trong cuộc họp này.</div>
                ) : (
                  <table className="table">
                    <thead>
                      <tr>
                        <th>Xong</th>
                        <th>Công việc</th>
                        <th>Người phụ trách</th>
                        <th>Hạn</th>
                        <th>Mốc</th>
                      </tr>
                    </thead>
                    <tbody>
                      {selected.action_items.map((a) => (
                        <tr key={a.id}>
                          <td>
                            <input
                              type="checkbox"
                              checked={a.status === 'done'}
                              disabled={!canEdit}
                              onChange={async (e) => {
                                await api.patchAction(selected.meeting.id, a.id, {
                                  status: e.target.checked ? 'done' : 'open',
                                });
                                await openMeeting(selected.meeting.id);
                              }}
                            />
                          </td>
                          <td>
                            <div style={{ textDecoration: a.status === 'done' ? 'line-through' : 'none' }}>{a.title}</div>
                            {a.dependency && <div className="meta">Phụ thuộc: {a.dependency}</div>}
                          </td>
                          <td>{a.assignee_name}</td>
                          <td>{a.due_date_iso ? `${a.due_date_iso} (${a.due_text_raw})` : a.due_text_raw}</td>
                          <td>
                            <button className="seg-time" onClick={() => { setDetailTab('transcript'); seekToMs(a.evidence_start_ms); }}>
                              {a.evidence_end_ms > a.evidence_start_ms + 1000 ? `${formatMs(a.evidence_start_ms)}–${formatMs(a.evidence_end_ms)}` : formatMs(a.evidence_start_ms)}
                            </button>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )}
              </div>
            )}

            {detailTab === 'share' && isOwner && (
              <div className="card">
                <form
                  onSubmit={async (e) => {
                    e.preventDefault();
                    const emailToShare = shareEmail.trim();
                    if (!emailToShare) return;
                    try {
                      await api.share(selected.meeting.id, emailToShare, shareRole);
                      setShareEmail('');
                      setShareDropdownOpen(false);
                      await openMeeting(selected.meeting.id);
                      setNotice({ kind: 'ok', text: 'Đã cập nhật quyền chia sẻ.' });
                    } catch (err) {
                      setNotice({ kind: 'error', text: (err as Error).message });
                    }
                  }}
                  style={{ display: 'flex', gap: '0.5rem', flexWrap: 'wrap', marginBottom: '1rem' }}
                >
                  <div className="share-input-wrap">
                    <input
                      type="text"
                      inputMode="email"
                      autoComplete="off"
                      placeholder="Nhập tên hoặc chọn email người nhận..."
                      value={shareEmail}
                      onFocus={() => setShareDropdownOpen(true)}
                      onBlur={() => setShareDropdownOpen(false)}
                      onChange={(e) => {
                        setShareEmail(e.target.value);
                        setShareDropdownOpen(true);
                      }}
                      onKeyDown={(e) => {
                        if (!shareDropdownOpen && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
                          setShareDropdownOpen(true);
                          return;
                        }
                        if (e.key === 'Escape') {
                          setShareDropdownOpen(false);
                          return;
                        }
                        if (e.key === 'ArrowDown' && shareSuggestions.length > 0) {
                          e.preventDefault();
                          setShareActiveIdx((idx) => (idx + 1) % shareSuggestions.length);
                        } else if (e.key === 'ArrowUp' && shareSuggestions.length > 0) {
                          e.preventDefault();
                          setShareActiveIdx((idx) => (idx - 1 + shareSuggestions.length) % shareSuggestions.length);
                        } else if (
                          e.key === 'Enter' &&
                          shareDropdownOpen &&
                          shareSuggestions.length > 0 &&
                          shareEmail.trim().toLowerCase() !== shareSuggestions[shareActiveIdx]?.email.toLowerCase()
                        ) {
                          e.preventDefault();
                          setShareEmail(shareSuggestions[shareActiveIdx].email);
                          setShareDropdownOpen(false);
                        }
                      }}
                      style={{ width: '100%' }}
                    />
                    {shareDropdownOpen && (shareSuggestions.length > 0 || shareEmail.trim().length > 0) && (
                      <div className="share-suggest-menu" role="listbox" aria-label="Gợi ý người nhận">
                        {shareSuggestions.length > 0 ? (
                          shareSuggestions.map((u, idx) => {
                            const initial = (u.display_name || u.email).trim().charAt(0).toUpperCase();
                            return (
                              <button
                                key={u.id}
                                type="button"
                                role="option"
                                aria-selected={idx === shareActiveIdx}
                                className={`share-suggest-item ${idx === shareActiveIdx ? 'active' : ''}`}
                                onMouseEnter={() => setShareActiveIdx(idx)}
                                onMouseDown={(e) => {
                                  e.preventDefault();
                                  setShareEmail(u.email);
                                  setShareDropdownOpen(false);
                                }}
                              >
                                <span className="share-avatar" aria-hidden="true">{initial}</span>
                                <span className="share-suggest-text">
                                  <span className="share-suggest-name">{u.display_name}</span>
                                  <span className="share-suggest-email">{u.email}</span>
                                </span>
                              </button>
                            );
                          })
                        ) : (
                          <div className="share-suggest-empty">
                            Chưa có người dùng khớp trong hệ thống (người nhận cần đăng nhập ít nhất 1 lần).
                          </div>
                        )}
                      </div>
                    )}
                  </div>
                  <select value={shareRole} onChange={(e) => setShareRole(e.target.value as 'viewer' | 'editor')}>
                    <option value="viewer">Chỉ xem</option>
                    <option value="editor">Chỉnh sửa</option>
                  </select>
                  <button className="primary" type="submit">Chia sẻ</button>
                </form>

                {selected.permissions.length === 0 ? (
                  <div className="meta">Cuộc họp đang ở chế độ riêng tư.</div>
                ) : (
                  <table className="table">
                    <thead><tr><th>Người / Nhóm</th><th>Quyền</th><th /></tr></thead>
                    <tbody>
                      {selected.permissions.map((p) => (
                        <tr key={p.id}>
                          <td>{p.label}</td>
                          <td>{p.role === 'editor' ? 'Chỉnh sửa' : 'Chỉ xem'}</td>
                          <td>
                            <button className="danger" onClick={async () => { await api.revokeShare(selected.meeting.id, p.id); await openMeeting(selected.meeting.id); }}>
                              Thu hồi
                            </button>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )}
              </div>
            )}
          </div>
        ) : nav === 'meetings' || nav === 'trash' ? (
          <div>
            <div className="topbar">
              <h1 style={{ margin: 0, fontSize: '1.35rem' }}>
                {nav === 'trash' ? 'Thùng rác' : 'Cuộc họp'}
              </h1>
              <input
                className="search-input"
                placeholder="Tìm theo tên, nội dung (hỗ trợ không dấu)..."
                value={query}
                onChange={(e) => setQuery(e.target.value)}
              />
            </div>

            {loadingList ? (
              <div className="empty-state">Đang tải danh sách...</div>
            ) : items.length === 0 ? (
              <div className="card empty-state">
                {nav === 'trash'
                  ? 'Thùng rác đang trống.'
                  : 'Chưa có cuộc họp nào. Khi ghi âm trên máy tính, cuộc họp sẽ tự xuất hiện tại đây.'}
              </div>
            ) : (
              items.map((m) => {
                const syncing = m.status === 'uploading' || m.status === 'local_syncing';
                const canRenameCard =
                  nav === 'meetings' &&
                  !m.local_only &&
                  m.status !== 'local_syncing' &&
                  (m.my_role === 'owner' || m.my_role === 'editor');
                const isRenamingThis = renamingId === m.id;
                return (
                  <div
                    key={m.id}
                    className="card meeting-card"
                    onClick={() => { if (!isRenamingThis) void openMeeting(m.id); }}
                  >
                    <div style={{ flex: 1, minWidth: 0 }}>
                      {isRenamingThis ? (
                        <form
                          className="rename-inline-form"
                          onClick={(e) => e.stopPropagation()}
                          onSubmit={(e) => {
                            e.preventDefault();
                            void submitRename(m.id, m.title);
                          }}
                        >
                          <input
                            autoFocus
                            maxLength={200}
                            value={renameTitle}
                            onChange={(e) => setRenameTitle(e.target.value)}
                            onKeyDown={(e) => { if (e.key === 'Escape') cancelRename(); }}
                            placeholder="Nhập tên cuộc họp..."
                            style={{ flex: 1, minWidth: 180 }}
                          />
                          <button className="primary" type="submit" disabled={savingRename}>
                            {savingRename ? 'Đang lưu...' : 'Lưu'}
                          </button>
                          <button type="button" onClick={cancelRename} disabled={savingRename}>Hủy</button>
                        </form>
                      ) : (
                        <h3>
                          {m.title}
                          {syncing && (
                            <span className={`badge ${m.local_percent !== undefined ? 'local' : ''}`}>
                              {m.local_percent !== undefined ? `Trên máy • ${m.local_percent}%` : 'Đang đồng bộ...'}
                            </span>
                          )}
                          {m.is_confidential === 1 && <span className="badge private">Họp mật</span>}
                          {m.status === 'audio_purged' && <span className="badge">Chỉ giữ văn bản</span>}
                        </h3>
                      )}
                      <div className="meta">
                        {m.meeting_date} • {formatMs(m.duration_ms)}
                        {syncing
                          ? ` • ${m.local_label ?? (m.audio_count > 0 ? 'Có thể nghe trước • Đang đồng bộ' : 'Đang xử lý ngầm')}`
                          : ` • ${formatBytes(m.total_bytes)}`}
                      </div>
                      {syncing && m.local_percent !== undefined && (
                        <div className="sync-bar" style={{ maxWidth: 320 }}>
                          <div style={{ width: `${Math.max(4, Math.min(100, m.local_percent))}%` }} />
                        </div>
                      )}
                      {m.summary_short && <p style={{ margin: '0.35rem 0 0', fontSize: '0.9rem' }}>{m.summary_short}</p>}
                    </div>
                    <div className="meeting-card-right" onClick={(e) => e.stopPropagation()}>
                      <div className="meta">{m.my_role === 'owner' ? 'Chủ sở hữu' : m.my_role === 'editor' ? 'Chỉnh sửa' : 'Chỉ xem'}</div>
                      {canRenameCard && !isRenamingThis && (
                        <button
                          type="button"
                          className="btn-subtle"
                          onClick={() => startRename(m.id, m.title)}
                        >
                          Đổi tên
                        </button>
                      )}
                    </div>
                  </div>
                );
              })
            )}
          </div>
        ) : nav === 'dictionary' ? (
          <div>
            <h1 style={{ margin: '0 0 1rem', fontSize: '1.35rem' }}>Từ điển riêng</h1>
            <div className="card">
              <form
                onSubmit={async (e) => {
                  e.preventDefault();
                  if (!newTerm.trim()) return;
                  await api.addTerm(newTerm.trim(), newHint.trim() || undefined);
                  setNewTerm('');
                  setNewHint('');
                  const d = await api.dictionary();
                  setDictTerms(d.items);
                }}
                style={{ display: 'flex', gap: '0.5rem', flexWrap: 'wrap', marginBottom: '1rem' }}
              >
                <input placeholder="Tên riêng, viết tắt, thuật ngữ..." value={newTerm} onChange={(e) => setNewTerm(e.target.value)} />
                <input placeholder="Gợi ý cách đọc (tùy chọn)" value={newHint} onChange={(e) => setNewHint(e.target.value)} />
                <button className="primary" type="submit">Thêm từ</button>
              </form>
              {dictTerms.length === 0 ? (
                <div className="meta">Chưa có từ nào trong từ điển.</div>
              ) : (
                <table className="table">
                  <thead><tr><th>Từ</th><th>Gợi ý</th><th /></tr></thead>
                  <tbody>
                    {dictTerms.map((t) => (
                      <tr key={t.id}>
                        <td>{t.term}</td>
                        <td className="meta">{t.pronunciation_hint ?? '—'}</td>
                        <td>
                          <button className="danger" onClick={async () => { await api.deleteTerm(t.id); setDictTerms((prev) => prev.filter((x) => x.id !== t.id)); }}>
                            Xóa
                          </button>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          </div>
        ) : (
          <div>
            <h1 style={{ margin: '0 0 1rem', fontSize: '1.35rem' }}>Dung lượng lưu trữ</h1>
            {adminReport ? (
              <div className="card">
                <p>
                  Đang dùng <strong>{formatBytes(adminReport.storage.usedBytes)}</strong> / {formatBytes(adminReport.storage.maxBytes)} ({adminReport.storage.percentUsed.toFixed(1)}%)
                </p>
                <p className="meta">
                  Tổng cuộc họp: {adminReport.counts.meetings_total} • Trong thùng rác: {adminReport.counts.trash_count}
                </p>
                <table className="table">
                  <thead><tr><th>Người dùng</th><th>Số cuộc họp</th><th>Dung lượng</th></tr></thead>
                  <tbody>
                    {adminReport.by_user.map((u) => (
                      <tr key={u.email}>
                        <td>{u.display_name} ({u.email})</td>
                        <td>{u.meeting_count}</td>
                        <td>{formatBytes(u.bytes_used)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ) : (
              <div className="card empty-state">Đang tải thống kê...</div>
            )}
          </div>
        )}
      </main>
      </div>
    </>
  );
}
