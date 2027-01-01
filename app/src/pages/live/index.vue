<template>
  <div class="live-page">
    <a-card class="live-card" :bordered="false" :body-style="{ padding: '14px' }">
      <template #title>
        <div class="live-card-title"><span>直播间监控</span><a-button size="small" type="text" @click="refreshAll"><ReloadOutlined />刷新</a-button></div>
      </template>
      <div class="live-anchor-box">
        <div class="live-anchor-head">
          <span class="live-anchor-title">查找博主监控</span>
          <a-button size="small" :loading="anchorsLoading" @click="loadAnchors(true)"><ReloadOutlined />刷新</a-button>
        </div>
        <div class="live-anchor-search-row">
          <a-input v-model:value="anchorKeyword" allow-clear placeholder="输入博主昵称或抖音号查找" class="live-anchor-search" @focus="onAnchorFocus">
            <template #prefix><SearchOutlined /></template>
          </a-input>
          <a-button v-if="!anchorsLoaded && !anchorsLoading" type="primary" @click="loadAnchors(false)">查找博主</a-button>
          <span v-else-if="anchorsLoaded" class="live-hint">共 {{ anchorTotal }} 位关注博主{{ anchorKeyword.trim() ? `，匹配 ${filteredAnchors.length} 位` : '' }}</span>
        </div>
        <div v-if="anchorsWarning" class="live-anchor-warning">{{ anchorsWarning }}</div>
        <div v-if="anchorsLoading && !anchors.length" class="live-empty live-anchor-empty"><a-spin size="small" /> 正在读取关注列表…</div>
        <div v-else-if="anchorsLoaded && !filteredAnchors.length" class="live-empty live-anchor-empty">
          {{ anchors.length ? `没有匹配「${anchorKeyword.trim()}」的博主` : '关注列表里还没有找到博主，可在下方粘贴任意博主主页链接添加' }}
        </div>
        <div v-else-if="filteredAnchors.length" class="live-anchor-list">
          <div v-for="a in filteredAnchors" :key="a.secUid" class="live-anchor-item">
            <a-avatar :src="a.avatarUrl" :size="36">{{ (a.nickName || '博').slice(0, 1) }}</a-avatar>
            <div class="live-anchor-info">
              <span class="live-anchor-name">{{ a.nickName || '未命名博主' }}</span>
              <span v-if="a.uniqueId" class="live-anchor-id">抖音号 {{ a.uniqueId }}</span>
            </div>
            <a-button size="small" type="primary" :disabled="isAnchorAdded(a)" :loading="addingAnchorSec === a.secUid" @click="addAnchor(a)">
              {{ isAnchorAdded(a) ? '已监控' : '开播自动录' }}
            </a-button>
          </div>
        </div>
        <div class="live-hint live-anchor-hint">点「开播自动录」即可加入监控：已关注博主直接选，未关注的博主可在下方粘贴主页链接添加。开播后后台自动录屏，下播自动收尾。</div>
      </div>
      <div class="live-add-row">
        <a-input-search
          v-model:value="newRoomUrl"
          placeholder="粘贴直播间链接/房间号，或未关注博主的主页链接（douyin.com/user/...）"
          enter-button="添加监控"
          :loading="addingRoom"
          @search="addRoom"
        />
      </div>
      <div v-if="roomsLoading && !rooms.length" class="live-empty"><a-spin /> 加载中…</div>
      <a-empty v-else-if="!rooms.length" description="还没有添加直播间" />
      <template v-else>
        <div class="live-search-row">
          <a-input v-model:value="roomKeyword" allow-clear placeholder="查找主播名称、房间号或直播间标题" class="live-search-input">
            <template #prefix><SearchOutlined /></template>
          </a-input>
          <span v-if="roomKeyword.trim()" class="live-hint">找到 {{ filteredRooms.length }} / {{ rooms.length }} 个</span>
        </div>
        <div v-if="!filteredRooms.length" class="live-empty">没有匹配「{{ roomKeyword.trim() }}」的直播间</div>
        <div v-else class="live-room-list">
        <div v-for="r in filteredRooms" :key="r.id" class="live-room-item">
          <div class="live-room-head">
            <div class="live-room-identity">
              <a-avatar :src="r.avatarUrl" :size="44">{{ (r.anchorName || '直').slice(0, 1) }}</a-avatar>
              <div class="live-room-name-wrap">
                <div class="live-room-name-line">
                  <span class="live-room-name">{{ r.anchorName || r.roomId }}</span>
                  <a-tag :color="roomStatusColor(r)">{{ roomStatusText(r) }}</a-tag>
                </div>
                <div class="live-room-sub">{{ r.secUid ? ('抖音号 ' + (r.uniqueId || r.roomId)) : ('房间号 ' + r.roomId) }}<span v-if="r.title"> · {{ r.title }}</span></div>
              </div>
            </div>
            <div class="live-room-switches">
              <label class="live-switch-item"><span>自动录屏</span><a-switch :checked="r.autoRecord" size="small" @change="(v:any) => updateRoom(r, { autoRecord: !!v })" /></label>
              <label class="live-switch-item"><span>启用监控</span><a-switch :checked="r.enabled" size="small" @change="(v:any) => updateRoom(r, { enabled: !!v })" /></label>
            </div>
          </div>
          <div class="live-room-meta">
            <span v-if="r.lastCheckAt">最近检查：{{ formatTime(r.lastCheckAt) }}</span>
            <span v-if="r.lastLiveAt">最近开播：{{ formatTime(r.lastLiveAt) }}</span>
            <span v-if="r.lastRecordAt">最近录制：{{ formatTime(r.lastRecordAt) }}</span>
          </div>
          <div v-if="r.lastError" class="live-error-text">{{ r.lastError }}</div>
          <div class="live-room-actions">
            <a-button size="small" :loading="checkingId === r.id" @click="checkRoom(r)">检查状态</a-button>
            <a-button v-if="!r.isRecording" size="small" type="primary" :loading="startingId === r.id" @click="startRoom(r)"><VideoCameraOutlined />开始录制</a-button>
            <a-button v-else size="small" danger :loading="stoppingId === r.id" @click="stopRoom(r)">停止录制</a-button>
            <a-button size="small" @click="openRoomPage(r)">{{ r.secUid ? '打开主页' : '打开直播间' }}</a-button>
            <a-popconfirm title="确认删除该博主监控及其全部录屏、录音文件？此操作不可恢复。" @confirm="deleteRoom(r)">
              <a-button size="small" danger :disabled="r.isRecording">删除</a-button>
            </a-popconfirm>
          </div>
        </div>
        </div>
      </template>
    </a-card>

    <a-card class="live-card" :bordered="false" :body-style="{ padding: '14px' }">
      <template #title>
        <div class="live-card-title"><span>录制记录</span><a-button size="small" type="text" @click="loadRecordings(true)"><ReloadOutlined />刷新</a-button></div>
      </template>
      <div v-if="recordingsLoading && !recordings.length" class="live-empty"><a-spin /> 加载中…</div>
      <a-empty v-else-if="!recordings.length" description="还没有录制记录" />
      <div v-else class="live-recording-list">
        <div v-for="rec in recordings" :key="rec.id" class="live-recording-item">
          <div class="live-recording-head">
            <div class="live-recording-title">
              <span class="live-room-name">{{ rec.anchorName || rec.roomId }}</span>
              <a-tag :color="recordingStatusColor(rec.status)">{{ recordingStatusText(rec.status) }}</a-tag>
              <a-tag v-if="hasMp4(rec)" color="blue">{{ isDirectMp4(rec) ? 'MP4' : '已转 MP4' }}</a-tag>
            </div>
            <span class="live-recording-size">{{ formatSize(rec.fileSize) }}</span>
          </div>
          <div v-if="rec.title" class="live-room-sub">{{ rec.title }}</div>
          <div class="live-room-meta">
            <span>开始：{{ formatTime(rec.startedAt) }}</span>
            <span v-if="rec.endedAt">结束：{{ formatTime(rec.endedAt) }}</span>
            <span v-if="rec.quality">画质：{{ rec.quality }}</span>
          </div>
          <div class="live-recording-path">{{ rec.mp4Path || rec.filePath || '—' }}</div>
          <div v-if="rec.error" class="live-error-text">{{ rec.error }}</div>
          <div class="live-room-actions">
            <a-button size="small" type="primary" :loading="previewLoadingId === rec.id" :disabled="rec.status === 'recording'" @click="previewRecording(rec)"><PlayCircleOutlined />查看</a-button>
            <a-button v-if="!isDirectMp4(rec)" size="small" :loading="downloadingId === rec.id" :disabled="rec.status === 'recording'" @click="downloadRecording(rec, false)"><DownloadOutlined />下载 FLV</a-button>
            <a-button v-if="hasMp4(rec)" size="small" :loading="downloadingId === rec.id" :disabled="rec.status === 'recording'" @click="downloadRecording(rec, true)"><DownloadOutlined />下载 MP4</a-button>
            <a-button v-else-if="!isDirectMp4(rec)" size="small" :loading="convertingId === rec.id" :disabled="rec.status === 'recording' || rec.status === 'failed'" @click="convertRecording(rec)"><SyncOutlined />转 MP4</a-button>
            <a-button size="small" @click="copyPath(rec.mp4Path || rec.filePath)">复制路径</a-button>
            <a-popconfirm title="确认删除录制记录及对应原文件（FLV/MP4）？此操作不可恢复。" @confirm="deleteRecording(rec)">
              <a-button size="small" danger :disabled="rec.status === 'recording'">删除</a-button>
            </a-popconfirm>
          </div>
        </div>
        <div v-if="recordings.length < recordingsTotal" class="live-load-more">
          <a-button :loading="recordingsLoading" @click="loadMoreRecordings">加载更多（{{ recordings.length }} / {{ recordingsTotal }}）</a-button>
        </div>
      </div>
    </a-card>

    <a-modal v-model:visible="previewVisible" :title="previewTitle" width="min(960px, 96vw)" :footer="null" destroy-on-close @cancel="closePreview">
      <div v-if="previewLoading" class="live-empty"><a-spin /> 正在加载录制文件…</div>
      <video v-else-if="previewUrl" :src="previewUrl" controls autoplay playsinline class="live-preview-video"></video>
      <a-empty v-else description="录制文件暂不可预览" />
    </a-modal>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import dayjs from 'dayjs';
import { message } from 'ant-design-vue';
import { DownloadOutlined, PlayCircleOutlined, ReloadOutlined, SearchOutlined, SyncOutlined, VideoCameraOutlined } from '@ant-design/icons-vue';
import http from '@/store/http';

interface LiveRoom {
  id: string; roomId: string; sourceUrl?: string; secUid?: string; uid?: string; uniqueId?: string; anchorName?: string; title?: string;
  coverUrl?: string; avatarUrl?: string; enabled: boolean; autoRecord: boolean;
  status: string; isRecording: boolean; lastCheckAt?: string; lastLiveAt?: string;
  lastRecordAt?: string; lastError?: string; createdAt: string;
}
interface LiveAnchor {
  secUid: string; uid?: string; uniqueId?: string; nickName?: string; avatarUrl?: string;
}
interface LiveRecording {
  id: string; roomDbId: string; roomId: string; anchorName?: string; title?: string;
  filePath?: string; mp4Path?: string; quality?: string; status: string;
  startedAt: string; endedAt?: string; fileSize: number; error?: string;
}

const anchors = ref<LiveAnchor[]>([]);
const anchorKeyword = ref('');
const anchorTotal = ref(0);
const anchorsLoading = ref(false);
const anchorsLoaded = ref(false);
const anchorsWarning = ref('');
const addingAnchorSec = ref('');
const rooms = ref<LiveRoom[]>([]);
const roomKeyword = ref('');
const roomsLoading = ref(false);
const newRoomUrl = ref('');
const addingRoom = ref(false);
const checkingId = ref('');
const startingId = ref('');
const stoppingId = ref('');
const recordings = ref<LiveRecording[]>([]);
const recordingsTotal = ref(0);
const recordingsLoading = ref(false);
const recordingPage = ref(1);
const convertingId = ref('');
const downloadingId = ref('');
let pollTimer: number | undefined;
let disposed = false;
const previewVisible = ref(false);
const previewLoading = ref(false);
const previewLoadingId = ref('');
const previewUrl = ref('');
const previewRec = ref<LiveRecording | null>(null);
const previewTitle = computed(() => {
  const rec = previewRec.value;
  if (!rec) return '查看录制';
  return `${rec.anchorName || rec.roomId || '录制'} · ${formatTime(rec.startedAt)}`;
});
function isDirectMp4(rec: LiveRecording) { return (rec.filePath || '').toLowerCase().endsWith('.mp4'); }
function hasMp4(rec: LiveRecording) { return !!rec.mp4Path || isDirectMp4(rec); }

const filteredAnchors = computed(() => {
  const kw = anchorKeyword.value.trim().toLowerCase();
  if (!kw) return anchors.value;
  return anchors.value.filter(a => {
    const text = [a.nickName, a.uniqueId, a.uid].filter(Boolean).join(' ').toLowerCase();
    return text.includes(kw);
  });
});
const filteredRooms = computed(() => {
  const kw = roomKeyword.value.trim().toLowerCase();
  if (!kw) return rooms.value;
  return rooms.value.filter(r => {
    const text = [r.anchorName, r.roomId, r.uniqueId, r.title, r.sourceUrl, r.lastError].filter(Boolean).join(' ').toLowerCase();
    return text.includes(kw);
  });
});
function formatTime(v?: string) { return v ? dayjs(v).format('MM-DD HH:mm:ss') : '—'; }
function formatSize(bytes?: number) {
  if (!bytes) return '0 MB';
  if (bytes >= 1024 * 1024 * 1024) return (bytes / 1024 / 1024 / 1024).toFixed(2) + ' GB';
  return (bytes / 1024 / 1024).toFixed(1) + ' MB';
}
function roomStatusText(r: LiveRoom) {
  if (r.isRecording) return '录制中';
  if (r.status === 'live') return '直播中';
  if (r.status === 'error') return '检查异常';
  return r.enabled ? '未开播' : '已停用';
}
function roomStatusColor(r: LiveRoom) {
  if (r.isRecording) return 'red';
  if (r.status === 'live') return 'green';
  if (r.status === 'error') return 'orange';
  return 'default';
}
function recordingStatusText(s: string) {
  return ({ recording: '录制中', completed: '已完成', stopped: '已停止', failed: '失败' } as Record<string, string>)[s] || s;
}
function recordingStatusColor(s: string) {
  return ({ recording: 'red', completed: 'success', stopped: 'default', failed: 'error' } as Record<string, string>)[s] || 'default';
}

async function loadRooms(silent = false) {
  if (!silent) roomsLoading.value = true;
  try {
    const res: any = await http.request('/api/live/rooms', 'get', undefined, { silent: true } as any);
    rooms.value = res.data || [];
  } catch (e: any) { if (!silent) message.error(e?.message || '加载直播间失败'); }
  finally { if (!silent) roomsLoading.value = false; }
}
async function loadRecordings(reset = false) {
  if (reset) { recordingPage.value = 1; recordings.value = []; }
  recordingsLoading.value = true;
  try {
    const res: any = await http.request('/api/live/recordings', 'get', { page: recordingPage.value, pageSize: 10 }, { silent: true } as any);
    const data = res.data || {};
    if (recordingPage.value === 1) recordings.value = data.records || [];
    else recordings.value = recordings.value.concat(data.records || []);
    recordingsTotal.value = data.total || 0;
  } catch (e: any) { if (!reset) message.error(e?.message || '加载录制记录失败'); }
  finally { recordingsLoading.value = false; }
}
function loadMoreRecordings() { recordingPage.value++; loadRecordings(false); }
async function refreshAll() { await Promise.all([loadRooms(), loadRecordings(true)]); }

async function loadAnchors(refresh = false) {
  if (anchorsLoading.value) return;
  anchorsLoading.value = true;
  if (refresh) anchorsWarning.value = '';
  try {
    const res: any = await http.request('/api/live/anchor-candidates', 'get', { refresh: refresh ? 'true' : 'false' }, { silent: true } as any);
    const data = res.data || {};
    anchors.value = data.list || [];
    anchorTotal.value = data.totalFollowing || anchors.value.length;
    anchorsWarning.value = data.warning || '';
    anchorsLoaded.value = true;
  } catch (e: any) {
    anchorsLoaded.value = true;
    anchorsWarning.value = (e?.message || '读取关注列表失败') + '，可点右上角刷新重试';
  } finally { anchorsLoading.value = false; }
}
function onAnchorFocus() {
  if (!anchorsLoaded.value && !anchorsLoading.value) loadAnchors(false);
}
function isAnchorAdded(a: LiveAnchor) {
  return rooms.value.some(r => r.secUid && r.secUid === a.secUid);
}
async function addAnchor(a: LiveAnchor) {
  if (!a.secUid || addingAnchorSec.value) return;
  addingAnchorSec.value = a.secUid;
  try {
    await http.request('/api/live/rooms/add', 'post_json', { url: `https://www.douyin.com/user/${a.secUid}`, name: a.nickName || '' });
    message.success('已加入监控，开播后会自动录屏');
    await loadRooms(true);
  } catch (e: any) { message.error(e?.message || '添加监控失败'); }
  finally { addingAnchorSec.value = ''; }
}
async function addRoom() {
  const url = newRoomUrl.value.trim();
  if (!url) return;
  addingRoom.value = true;
  try {
    await http.request('/api/live/rooms/add', 'post_json', { url });
    newRoomUrl.value = '';
    message.success('监控已添加');
    await loadRooms(true);
  } catch (e: any) { message.error(e?.message || '添加直播间失败'); }
  finally { addingRoom.value = false; }
}
async function updateRoom(r: LiveRoom, patch: { autoRecord?: boolean; enabled?: boolean }) {
  try {
    await http.request('/api/live/rooms/update', 'post_json', { id: r.id, ...patch });
    Object.assign(r, patch);
    if (patch.enabled === false) r.isRecording = false;
    await loadRooms(true);
  } catch (e: any) { message.error(e?.message || '修改失败'); await loadRooms(true); }
}
async function checkRoom(r: LiveRoom) {
  checkingId.value = r.id;
  try {
    const res: any = await http.request('/api/live/rooms/check', 'post_json', { id: r.id });
    message.success(res.data?.isLive ? '直播中' : '当前未开播');
    await loadRooms(true);
  } catch (e: any) { message.error(e?.message || '检查状态失败'); await loadRooms(true); }
  finally { checkingId.value = ''; }
}
async function startRoom(r: LiveRoom) {
  startingId.value = r.id;
  try {
    await http.request('/api/live/rooms/start', 'post_json', { id: r.id });
    message.success('已开始录制');
    await Promise.all([loadRooms(true), loadRecordings(true)]);
  } catch (e: any) { message.error(e?.message || '开始录制失败'); }
  finally { startingId.value = ''; }
}
async function stopRoom(r: LiveRoom) {
  stoppingId.value = r.id;
  try {
    await http.request('/api/live/rooms/stop', 'post_json', { id: r.id });
    message.success('已停止录制');
    await Promise.all([loadRooms(true), loadRecordings(true)]);
  } catch (e: any) { message.error(e?.message || '停止录制失败'); }
  finally { stoppingId.value = ''; }
}
async function deleteRoom(r: LiveRoom) {
  try {
    const res: any = await http.request('/api/live/rooms/delete', 'post_json', { id: r.id });
    message.success(res?.message || '已删除博主监控及录屏文件');
    await Promise.all([loadRooms(true), loadRecordings(true)]);
  } catch (e: any) { message.error(e?.message || '删除失败'); }
}
function openRoomPage(r: LiveRoom) {
  window.open(r.sourceUrl || `https://live.douyin.com/${r.roomId}`, '_blank', 'noopener');
}
async function convertRecording(rec: LiveRecording) {
  convertingId.value = rec.id;
  try {
    await http.request('/api/live/recordings/convert', 'post_json', { id: rec.id }, { timeout: 0 } as any);
    message.success('已转换为 MP4');
    await loadRecordings(true);
  } catch (e: any) { message.error(e?.message || '转换失败'); }
  finally { convertingId.value = ''; }
}
async function deleteRecording(rec: LiveRecording) {
  try {
    await http.request('/api/live/recordings/delete', 'post_json', { id: rec.id });
    message.success('已删除记录和原文件');
    await loadRecordings(true);
  } catch (e: any) { message.error(e?.message || '删除失败'); }
}
function revokePreviewUrl() {
  if (previewUrl.value) {
    URL.revokeObjectURL(previewUrl.value);
    previewUrl.value = '';
  }
}
function closePreview() {
  previewVisible.value = false;
  previewLoading.value = false;
  previewLoadingId.value = '';
  previewRec.value = null;
  revokePreviewUrl();
}
async function previewRecording(rec: LiveRecording) {
  if (rec.status === 'recording') { message.warning('录制尚未结束，请停止后再查看'); return; }
  revokePreviewUrl();
  previewRec.value = rec;
  previewVisible.value = true;
  previewLoading.value = true;
  previewLoadingId.value = rec.id;
  try {
    const blob: any = await http.request(`/api/live/recordings/${encodeURIComponent(rec.id)}/download?mp4=true`, 'get', undefined, { responseType: 'blob', timeout: 0 } as any);
    if (previewVisible.value && previewRec.value?.id === rec.id) previewUrl.value = URL.createObjectURL(blob);
  } catch (e: any) { message.error(e?.message || '加载录制文件失败'); }
  finally {
    if (previewLoadingId.value === rec.id) previewLoadingId.value = '';
    previewLoading.value = false;
  }
}
async function copyPath(path?: string) {
  if (!path) return;
  try {
    const { default: Clipboard } = await import('clipboard');
    Clipboard.copy(path);
    message.success('路径已复制');
  } catch { message.error('复制失败，请手动复制'); }
}
async function downloadRecording(rec: LiveRecording, mp4: boolean) {
  downloadingId.value = rec.id;
  try {
    const blob: any = await http.request(`/api/live/recordings/${encodeURIComponent(rec.id)}/download${mp4 ? '?mp4=true' : ''}`, 'get', undefined, { responseType: 'blob', timeout: 0 } as any);
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    const path = mp4 ? rec.mp4Path : rec.filePath;
    a.href = url;
    a.download = (path || `${rec.anchorName || rec.roomId}_${rec.startedAt}.${mp4 ? 'mp4' : 'flv'}`).replace(/\\/g, '/').split('/').pop() || 'recording';
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  } catch (e: any) { message.error(e?.message || '下载失败，文件可能已不存在'); }
  finally { downloadingId.value = ''; }
}

onMounted(async () => {
  await refreshAll();
  pollTimer = window.setInterval(async () => {
    if (disposed || document.hidden) return;
    await loadRooms(true);
    const hasRecording = rooms.value.some(r => r.isRecording) || recordings.value.some(r => r.status === 'recording');
    if (hasRecording) await loadRecordings(true);
    else await loadRecordings(false).catch(() => {});
  }, 7000);
});
onUnmounted(() => { disposed = true; if (pollTimer) window.clearInterval(pollTimer); revokePreviewUrl(); });
</script>

<style scoped>
.live-page { padding: 10px; display: flex; flex-direction: column; gap: 12px; max-width: 1100px; margin: 0 auto; box-sizing: border-box; }
.live-card { border-radius: 8px; }
.live-card-title { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.live-hint { margin-top: 8px; font-size: 12px; color: #888; word-break: break-all; line-height: 1.5; }
.live-add-row { margin-bottom: 10px; }
.live-search-row { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; }
.live-search-input { max-width: 360px; }
.live-search-row .live-hint { margin-top: 0; white-space: nowrap; }
.live-empty { padding: 30px 0; text-align: center; color: #888; }
.live-room-list, .live-recording-list { display: flex; flex-direction: column; gap: 10px; }
.live-room-item, .live-recording-item { border: 1px solid rgba(128,128,128,.2); border-radius: 8px; padding: 10px 12px; display: flex; flex-direction: column; gap: 7px; }
.live-room-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 10px; flex-wrap: wrap; }
.live-room-identity { display: flex; gap: 10px; min-width: 0; flex: 1 1 260px; }
.live-room-name-wrap { min-width: 0; flex: 1 1 auto; }
.live-room-name-line { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.live-room-name { font-weight: 600; font-size: 15px; word-break: break-all; }
.live-room-sub { font-size: 12px; color: #777; word-break: break-word; line-height: 1.45; }
.live-room-switches { display: flex; gap: 12px; flex-wrap: wrap; }
.live-switch-item { display: inline-flex; align-items: center; gap: 5px; font-size: 12px; color: #666; }
.live-room-meta { display: flex; flex-wrap: wrap; gap: 4px 14px; font-size: 12px; color: #777; }
.live-error-text { font-size: 12px; color: #cf1322; word-break: break-word; }
.live-room-actions { display: flex; gap: 8px; flex-wrap: wrap; }
.live-recording-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
.live-recording-title { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.live-recording-size { font-size: 12px; color: #666; }
.live-recording-path { font-size: 11px; color: #888; word-break: break-all; font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; }
.live-load-more { text-align: center; padding: 6px 0 2px; }
.live-preview-video { width: 100%; max-height: 70vh; background: #000; border-radius: 6px; display: block; }
@media (max-width: 726px) {
  .live-page { padding: 6px; gap: 10px; }
  .live-room-switches { width: 100%; }
  .live-room-actions :deep(.ant-btn) { flex: 1 1 auto; }
  .live-search-row { flex-wrap: wrap; gap: 4px; }
  .live-search-input { max-width: none; width: 100%; }
  .live-anchor-search { max-width: none; width: 100%; }
  .live-anchor-search-row :deep(.ant-btn) { width: 100%; }
}

.live-anchor-box { border: 1px solid rgba(128,128,128,.2); border-radius: 8px; padding: 10px 12px; margin-bottom: 12px; display: flex; flex-direction: column; gap: 8px; }
.live-anchor-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.live-anchor-title { font-weight: 600; font-size: 14px; }
.live-anchor-search-row { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.live-anchor-search { flex: 1 1 220px; max-width: 360px; }
.live-anchor-warning { font-size: 12px; color: #d48806; line-height: 1.5; word-break: break-word; }
.live-anchor-empty { padding: 14px 0; font-size: 13px; }
.live-anchor-list { display: flex; flex-direction: column; gap: 6px; max-height: 300px; overflow-y: auto; }
.live-anchor-item { display: flex; align-items: center; gap: 10px; padding: 6px 4px; border-bottom: 1px solid rgba(128,128,128,.12); }
.live-anchor-item:last-child { border-bottom: none; }
.live-anchor-info { flex: 1 1 auto; min-width: 0; display: flex; flex-direction: column; gap: 1px; }
.live-anchor-name { font-size: 14px; font-weight: 500; word-break: break-all; }
.live-anchor-id { font-size: 12px; color: #888; word-break: break-all; }
.live-anchor-hint { margin-top: 0; }
</style>
