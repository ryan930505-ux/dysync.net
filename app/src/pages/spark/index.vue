<template>
  <div class="spark-page">
    <a-card class="spark-card" :bordered="false" :body-style="{ padding: '14px' }">
      <div class="spark-toolbar">
        <div class="spark-toolbar-left">
          <span class="spark-label">抖音账号</span>
          <a-select v-model:value="cookieId" class="spark-account-select" placeholder="选择抖音账号" :loading="accountsLoading" @change="onAccountChange">
            <a-select-option v-for="a in accounts" :key="a.id" :value="a.id" :disabled="!a.hasCookie">
              {{ a.userName }}{{ a.hasCookie ? '' : '（未登录）' }}
            </a-select-option>
          </a-select>
        </div>
        <div class="spark-toolbar-actions">
          <a-button @click="refreshAll"><ReloadOutlined />刷新</a-button>
          <a-button type="primary" :loading="draftRunning" :disabled="!cookieId || !accounts.find(a => a.id === cookieId)?.hasCookie" @click="runAll">
            <FireOutlined />立即执行一轮
          </a-button>
        </div>
      </div>
      <a-alert v-if="!accounts.length && !accountsLoading" type="warning" show-icon message="还没有抖音账号，请先到「抖音授权」页扫码登录" />
      <a-alert v-else-if="cookieId && !currentAccount?.hasCookie" type="warning" show-icon message="当前账号没有 Cookie，请先到「抖音授权」页扫码登录" />
      <div v-if="config.lastRunAt || config.lastError || config.lastRunSummary" class="spark-last-run">
        <span v-if="config.lastRunDate">最近自动执行：{{ config.lastRunDate }}</span>
        <span v-if="config.lastRunSummary">结果：{{ config.lastRunSummary }}</span>
        <span v-if="config.running" class="spark-running-text"><a-spin size="small" /> 正在发送中…</span>
        <div v-if="config.lastError" class="spark-error-text">{{ config.lastError }}</div>
      </div>
    </a-card>

    <a-card class="spark-card" title="每日自动续火花设置" :bordered="false" :body-style="{ padding: '14px' }">
      <div class="spark-form-grid">
        <div class="spark-form-item">
          <label>启用自动续火花</label>
          <a-switch v-model:checked="config.enabled" />
        </div>
        <div class="spark-form-item">
          <label>时间窗口</label>
          <div class="spark-time-row">
            <a-input v-model:value="config.startTime" placeholder="08:00" maxlength="5" class="spark-time-input" />
            <span>至</span>
            <a-input v-model:value="config.endTime" placeholder="22:00" maxlength="5" class="spark-time-input" />
          </div>
        </div>
        <div class="spark-form-item">
          <label>发送间隔（秒）</label>
          <div class="spark-time-row">
            <a-input-number v-model:value="config.intervalMinSeconds" :min="5" :max="300" class="spark-interval-input" />
            <span>至</span>
            <a-input-number v-model:value="config.intervalMaxSeconds" :min="5" :max="300" class="spark-interval-input" />
          </div>
        </div>
        <div class="spark-form-item">
          <label>随机顺序</label>
          <a-switch v-model:checked="config.randomOrder" />
        </div>
      </div>
      <div class="spark-form-item spark-message-item">
        <label>消息模板（每行一条，每次随机选一条）</label>
        <a-textarea v-model:value="config.messageVariants" :rows="3" placeholder="续个火花🔥" maxlength="2000" show-count />
      </div>
      <div class="spark-form-actions">
        <span class="spark-hint">每天在时间窗口内自动执行一次；发送前会检查今天的聊天记录，已经聊过会自动跳过，不会重复发消息；发送失败或无法确认送达的不会当天自动重发。</span>
        <a-button type="primary" :loading="savingConfig" :disabled="!cookieId" @click="saveConfig"><SaveOutlined />保存设置</a-button>
      </div>
    </a-card>


    <a-card class="spark-card" title="成功日记" :bordered="false" :body-style="{ padding: '14px' }">
      <div class="spark-hint" style="margin-bottom: 8px;">每次续火花发送成功都会记在这里，按时间倒序显示最近 50 条。</div>
      <div v-if="!successLogs.length" class="spark-empty">还没有成功记录，发送成功后会出现在这里</div>
      <div v-else class="spark-success-list">
        <div v-for="log in successLogs" :key="log.id" class="spark-success-item">
          <div class="spark-success-main">
            <span class="spark-success-name">{{ log.friendName }}</span>
            <span class="spark-success-msg">{{ log.message }}</span>
          </div>
          <div class="spark-success-time">{{ formatLogTime(log.sentAt) }}</div>
        </div>
      </div>
    </a-card>

    <a-card class="spark-card" title="续火花好友" :bordered="false" :body-style="{ padding: '14px' }">
      <div class="spark-add-row">
        <a-input-search
          v-model:value="newFriendName"
          placeholder="输入聊天列表显示的好友昵称或备注名，回车添加"
          enter-button="添加好友"
          :loading="adding"
          :disabled="!cookieId"
          @search="addTarget"
        />
        <div class="spark-hint">也可以从下方查找互关好友直接添加；手动添加时昵称或备注名须与聊天列表完全一致（有多重同名会话时会自动跳过）。</div>
      </div>

      <div class="spark-mutual-box">
        <div class="spark-mutual-head">
          <span class="spark-mutual-title">查找互关好友</span>
          <a-button size="small" :loading="mutualLoading" :disabled="!cookieId || !currentAccount?.hasCookie" @click="loadMutual(true)">
            <ReloadOutlined />刷新
          </a-button>
        </div>
        <div class="spark-mutual-search-row">
          <a-input v-model:value="mutualKeyword" allow-clear placeholder="输入互关好友昵称或抖音号查找" class="spark-mutual-search" @focus="onMutualFocus">
            <template #prefix><SearchOutlined /></template>
          </a-input>
          <a-button v-if="!mutualLoaded && !mutualLoading" type="primary" :disabled="!cookieId" @click="loadMutual(false)"><SearchOutlined />查找互关好友</a-button>
          <span v-else-if="mutualLoaded" class="spark-hint">共 {{ mutuals.length }} 位互关好友{{ mutualKeyword.trim() ? `，匹配 ${filteredMutuals.length} 位` : '' }}</span>
        </div>
        <div v-if="mutualWarning" class="spark-mutual-warning">{{ mutualWarning }}</div>
        <div v-if="mutualLoading && !mutuals.length" class="spark-empty spark-mutual-empty"><a-spin size="small" /> 正在读取互关好友…</div>
        <div v-else-if="mutualLoaded && !filteredMutuals.length" class="spark-empty spark-mutual-empty">
          {{ mutuals.length ? `没有匹配「${mutualKeyword.trim()}」的互关好友` : '没有找到互关好友' }}
        </div>
        <div v-else-if="filteredMutuals.length" class="spark-mutual-list">
          <div v-for="m in filteredMutuals" :key="m.secUid || m.friendName" class="spark-mutual-item">
            <a-avatar :src="m.avatarUrl" :size="32">{{ (m.friendName || '好').slice(0, 1) }}</a-avatar>
            <div class="spark-mutual-info">
              <span class="spark-mutual-name">{{ m.friendName }}</span>
              <span v-if="m.uniqueId" class="spark-mutual-id">抖音号 {{ m.uniqueId }}</span>
            </div>
            <a-tag v-if="isFriendAdded(m)" color="success">已添加</a-tag>
            <a-button v-else size="small" type="primary" :loading="addingMutualSecUid === (m.secUid || m.friendName)" @click="addMutual(m)">添加</a-button>
          </div>
        </div>
        <div class="spark-hint">互关好友按抖音昵称添加；如果聊天列表显示的是备注名，请在下方手动输入备注名添加。</div>
      </div>

      <div v-if="targetsLoading && !targets.length" class="spark-empty"><a-spin /> 加载中…</div>
      <a-empty v-else-if="!targets.length" description="还没有添加续火花好友" />
      <template v-else>
        <div class="spark-search-row">
          <a-input v-model:value="targetKeyword" allow-clear placeholder="输入好友昵称或备注名查找" class="spark-search-input">
            <template #prefix><SearchOutlined /></template>
          </a-input>
          <span v-if="targetKeyword.trim()" class="spark-hint">找到 {{ filteredTargets.length }} / {{ targets.length }} 位</span>
        </div>
        <div v-if="!filteredTargets.length" class="spark-empty">没有匹配「{{ targetKeyword.trim() }}」的好友</div>
        <div v-else class="spark-target-list">
        <div v-for="t in filteredTargets" :key="t.id" class="spark-target-item">
          <div class="spark-target-head">
            <div class="spark-target-name">
              <span class="spark-friend-name">{{ t.friendName }}</span>
              <a-tag :color="statusColor(t)">{{ statusText(t) }}</a-tag>
            </div>
            <div class="spark-target-switch">
              <span class="spark-hint">{{ t.enabled ? '已启用' : '已停用' }}</span>
              <a-switch :checked="t.enabled" size="small" :disabled="t.lastStatus === 'running'" @change="(v:any) => toggleTarget(t, !!v)" />
            </div>
          </div>
          <div class="spark-target-meta">
            <span v-if="t.lastAttemptAt">最近尝试：{{ formatTime(t.lastAttemptAt) }}</span>
            <span v-if="t.lastMessage">消息：{{ t.lastMessage }}</span>
          </div>
          <div v-if="t.lastError" class="spark-target-error">失败原因：{{ t.lastError }}</div>
          <div class="spark-target-actions">
            <a-button size="small" type="primary" :disabled="!cookieId || draftRunning || t.lastStatus === 'running'" :loading="sendingId === t.id || t.lastStatus === 'running'" @click="sendOne(t)"><FireOutlined />立即发送</a-button>
            <a-button size="small" :disabled="t.lastStatus === 'running'" @click="resetTarget(t)">重置状态</a-button>
            <a-popconfirm title="确认删除这个好友目标？" @confirm="deleteTarget(t)">
              <a-button size="small" danger :disabled="t.lastStatus === 'running'">删除</a-button>
            </a-popconfirm>
          </div>
        </div>
        </div>
      </template>
    </a-card>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue';
import dayjs from 'dayjs';
import { message } from 'ant-design-vue';
import { FireOutlined, ReloadOutlined, SaveOutlined, SearchOutlined } from '@ant-design/icons-vue';
import http from '@/store/http';

interface Account { id: string; userName: string; hasCookie: boolean; status: number }
interface SparkConfig {
  id: string; enabled: boolean; startTime: string; endTime: string; messageVariants: string;
  intervalMinSeconds: number; intervalMaxSeconds: number; randomOrder: boolean;
  lastRunDate?: string; lastRunAt?: string; lastRunSummary?: string; lastError?: string; running: boolean;
}
interface MutualFriend {
  friendName: string; uniqueId?: string; avatarUrl?: string; secUid?: string; uid?: string; isAdded?: boolean;
}
interface SparkSuccessLog {
  id: string; targetId?: string; friendName: string; message?: string; sentDate?: string; sentAt: string;
}
interface SparkTarget {
  id: string; cookieId: string; friendName: string; enabled: boolean;
  lastSentDate?: string; lastAttemptDate?: string; lastStatus?: string; lastMessage?: string;
  lastError?: string; lastAttemptAt?: string; createdAt: string; sentToday: boolean;
}

const accounts = ref<Account[]>([]);
const accountsLoading = ref(false);
const cookieId = ref<string>('');
const config = reactive<SparkConfig>({
  id: '', enabled: false, startTime: '08:00', endTime: '22:00', messageVariants: '续个火花🔥',
  intervalMinSeconds: 15, intervalMaxSeconds: 45, randomOrder: true, running: false,
});
const targets = ref<SparkTarget[]>([]);
const successLogs = ref<SparkSuccessLog[]>([]);
const targetKeyword = ref('');
const targetsLoading = ref(false);
const savingConfig = ref(false);
const newFriendName = ref('');
const adding = ref(false);
const mutuals = ref<MutualFriend[]>([]);
const mutualKeyword = ref('');
const mutualLoading = ref(false);
const mutualLoaded = ref(false);
const mutualWarning = ref('');
const addingMutualSecUid = ref('');
const sendingId = ref('');
const dummy = ref(false);
let pollTimer: number | undefined;
let disposed = false;

const currentAccount = computed(() => accounts.value.find(a => a.id === cookieId.value));
const filteredTargets = computed(() => {
  const kw = targetKeyword.value.trim().toLowerCase();
  if (!kw) return targets.value;
  return targets.value.filter(t => {
    const name = (t.friendName || '').toLowerCase();
    const err = (t.lastError || '').toLowerCase();
    return name.includes(kw) || err.includes(kw);
  });
});
const filteredMutuals = computed(() => {
  const kw = mutualKeyword.value.trim().toLowerCase();
  if (!kw) return mutuals.value;
  return mutuals.value.filter(m => {
    const text = `${m.friendName || ''} ${m.uniqueId || ''}`.toLowerCase();
    return text.includes(kw);
  });
});
const draftRunning = ref(false);
function normalizeName(v?: string) { return (v || '').replace(/\s+/g, ' ').trim().toLowerCase(); }
function isFriendAdded(m: MutualFriend) {
  const name = normalizeName(m.friendName);
  return !!name && targets.value.some(t => normalizeName(t.friendName) === name);
}

function formatTime(v?: string) {
  return v ? dayjs(v).format('MM-DD HH:mm:ss') : '—';
}
function statusText(t: SparkTarget) {
  if (t.lastStatus === 'skipped') return '今日已聊·跳过';
  if (t.sentToday || t.lastStatus === 'success') return '已发送';
  if (t.lastStatus === 'running') return '发送中';
  if (t.lastStatus === 'failed') return '失败';
  return '未发送';
}
function statusColor(t: SparkTarget) {
  if (t.lastStatus === 'skipped') return 'cyan';
  if (t.sentToday || t.lastStatus === 'success') return 'success';
  if (t.lastStatus === 'running') return 'processing';
  if (t.lastStatus === 'failed') return 'error';
  return 'default';
}

async function loadAccounts() {
  accountsLoading.value = true;
  try {
    const res: any = await http.request('/api/spark/accounts', 'get', undefined, { silent: true } as any);
    accounts.value = res.data || [];
    if (!cookieId.value && accounts.value.length) {
      const preferred = accounts.value.find(a => a.hasCookie) || accounts.value[0];
      cookieId.value = preferred.id;
      await loadAccountData();
    }
  } catch (e: any) {
    if (!disposed) message.error(e?.message || '加载抖音账号失败');
  } finally { accountsLoading.value = false; }
}

async function loadConfig() {
  if (!cookieId.value) return;
  try {
    const res: any = await http.request('/api/spark/config', 'get', { cookieId: cookieId.value }, { silent: true } as any);
    Object.assign(config, res.data || {});
  } catch (e: any) { message.error(e?.message || '加载续火花设置失败'); }
}
async function loadTargets(silent = false) {
  if (!cookieId.value) { targets.value = []; return; }
  if (!silent) targetsLoading.value = true;
  try {
    const res: any = await http.request('/api/spark/targets', 'get', { cookieId: cookieId.value }, { silent: true } as any);
    targets.value = res.data || [];
  } catch (e: any) { if (!silent) message.error(e?.message || '加载好友列表失败'); }
  finally { if (!silent) targetsLoading.value = false; }
}
async function loadSuccessLogs(silent = false) {
  if (!cookieId.value) { successLogs.value = []; return; }
  try {
    const res: any = await http.request('/api/spark/success-logs', 'get', { cookieId: cookieId.value, limit: 50 }, { silent: true } as any);
    successLogs.value = res.data || [];
  } catch (e: any) { if (!silent) message.error(e?.message || '加载成功日记失败'); }
}
function formatLogTime(v?: string) {
  return v ? dayjs(v).format('MM-DD HH:mm:ss') : '';
}
async function loadMutual(refresh = false) {
  if (!cookieId.value || mutualLoading.value) return;
  mutualLoading.value = true;
  const requestedCookie = cookieId.value;
  if (refresh) mutualWarning.value = '';
  try {
    const res: any = await http.request('/api/spark/mutual-friends', 'get', { cookieId: requestedCookie, refresh: refresh ? 'true' : 'false' }, { silent: true } as any);
    if (requestedCookie !== cookieId.value) return;
    const data = res.data || {};
    mutuals.value = data.list || [];
    mutualWarning.value = data.warning || '';
    mutualLoaded.value = true;
  } catch (e: any) {
    mutualLoaded.value = true;
    mutualWarning.value = (e?.message || '读取互关好友失败') + '，可点右上角刷新重试';
  } finally { mutualLoading.value = false; }
}
function onMutualFocus() {
  if (!mutualLoaded.value && !mutualLoading.value) loadMutual(false);
}
async function loadAccountData() {
  if (!cookieId.value) return;
  mutuals.value = []; mutualKeyword.value = ''; mutualWarning.value = ''; mutualLoaded.value = false;
  successLogs.value = [];
  await Promise.all([loadConfig(), loadTargets(), loadSuccessLogs()]);
  void loadMutual(false);
}
async function onAccountChange() {
  await loadAccountData();
}
async function refreshAll() {
  await loadAccounts();
  if (cookieId.value) await Promise.all([loadConfig(), loadTargets(), loadSuccessLogs()]);
}
async function saveConfig() {
  if (!cookieId.value) return;
  savingConfig.value = true;
  try {
    const res: any = await http.request('/api/spark/config', 'post_json', { ...config, id: cookieId.value });
    Object.assign(config, res.data || {});
    message.success('续火花设置已保存');
  } catch (e: any) { message.error(e?.message || '保存失败'); }
  finally { savingConfig.value = false; }
}
async function addTarget() {
  const name = newFriendName.value.trim();
  if (!name || !cookieId.value) return;
  adding.value = true;
  try {
    await http.request('/api/spark/targets/add', 'post_json', { cookieId: cookieId.value, friendName: name });
    newFriendName.value = '';
    message.success('已添加好友');
    await loadTargets(true);
  } catch (e: any) { message.error(e?.message || '添加失败'); }
  finally { adding.value = false; }
}
async function addMutual(m: MutualFriend) {
  if (!cookieId.value || !m.friendName) return;
  const key = m.secUid || m.friendName;
  addingMutualSecUid.value = key;
  try {
    await http.request('/api/spark/targets/add', 'post_json', { cookieId: cookieId.value, friendName: m.friendName });
    message.success(`已添加互关好友「${m.friendName}」`);
    await loadTargets(true);
  } catch (e: any) {
    message.error(e?.message || '添加失败');
    await loadTargets(true);
  } finally { addingMutualSecUid.value = ''; }
}
async function toggleTarget(t: SparkTarget, enabled: boolean) {
  try {
    await http.request('/api/spark/targets/enable', 'post_json', { id: t.id, enabled });
    t.enabled = enabled;
  } catch (e: any) { message.error(e?.message || '修改失败'); await loadTargets(true); }
}
async function deleteTarget(t: SparkTarget) {
  try {
    await http.request('/api/spark/targets/delete', 'post_json', { id: t.id });
    message.success('已删除');
    await loadTargets(true);
  } catch (e: any) { message.error(e?.message || '删除失败'); }
}
async function resetTarget(t: SparkTarget) {
  try {
    await http.request('/api/spark/targets/reset', 'post_json', { id: t.id });
    message.success('状态已重置');
    await loadTargets(true);
  } catch (e: any) { message.error(e?.message || '重置失败'); }
}
async function sendOne(t: SparkTarget) {
  if (!cookieId.value) return;
  if (t.sentToday && !window.confirm(`今天已经给「${t.friendName}」发送过或今日已聊过，确定还要再检查并发送吗？`)) return;
  sendingId.value = t.id;
  try {
    await http.request('/api/spark/run', 'post_json', { cookieId: cookieId.value, targetId: t.id });
    message.success(`已开始给「${t.friendName}」发送，请稍后查看状态`);
    await loadTargets(true);
  } catch (e: any) { message.error(e?.message || '发送启动失败'); }
  finally { sendingId.value = ''; }
}
async function runAll() {
  if (!cookieId.value) return;
  draftRunning.value = true;
  try {
    await http.request('/api/spark/run', 'post_json', { cookieId: cookieId.value });
    message.success('已开始本轮续火花，请稍后刷新查看结果');
    await Promise.all([loadConfig(), loadTargets(true)]);
  } catch (e: any) { message.error(e?.message || '启动失败'); }
  finally { draftRunning.value = false; }
}

onMounted(async () => {
  await loadAccounts();
  pollTimer = window.setInterval(async () => {
    if (disposed || document.hidden || !cookieId.value) return;
    await loadTargets(true);
    await loadSuccessLogs(true);
    // 只刷新运行状态与最近结果，不覆盖用户正在编辑的表单字段
    try {
      const res: any = await http.request('/api/spark/config', 'get', { cookieId: cookieId.value }, { silent: true } as any);
      const d = res.data || {};
      config.running = !!d.running;
      config.lastRunDate = d.lastRunDate;
      config.lastRunAt = d.lastRunAt;
      config.lastRunSummary = d.lastRunSummary;
      config.lastError = d.lastError;
    } catch { }
  }, 7000);
});
onUnmounted(() => { disposed = true; if (pollTimer) window.clearInterval(pollTimer); });
</script>

<style scoped>
.spark-success-list { display: flex; flex-direction: column; gap: 8px; }
.spark-success-item { display: flex; justify-content: space-between; gap: 10px; padding: 8px 10px; border-radius: 6px; background: rgba(82,196,26,.08); }
.spark-success-main { display: flex; flex-wrap: wrap; gap: 6px 10px; min-width: 0; }
.spark-success-name { font-weight: 600; }
.spark-success-msg { color: #555; word-break: break-all; }
.spark-success-time { color: #888; font-size: 12px; white-space: nowrap; }

.spark-page { padding: 10px; display: flex; flex-direction: column; gap: 12px; max-width: 1100px; margin: 0 auto; box-sizing: border-box; }
.spark-card { border-radius: 8px; }
.spark-toolbar { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px; }
.spark-toolbar-left { display: flex; align-items: center; gap: 8px; flex: 1 1 260px; min-width: 0; }
.spark-label { white-space: nowrap; font-weight: 500; }
.spark-account-select { min-width: 180px; max-width: 100%; flex: 1 1 auto; }
.spark-toolbar-actions { display: flex; gap: 8px; flex-wrap: wrap; }
.spark-last-run { margin-top: 10px; padding: 8px 10px; border-radius: 6px; background: rgba(128,128,128,.08); font-size: 13px; display: flex; flex-wrap: wrap; gap: 6px 14px; color: #666; }
.spark-running-text { color: #1890ff; display: inline-flex; align-items: center; gap: 6px; }
.spark-error-text { color: #cf1322; flex: 1 1 100%; word-break: break-word; }
.spark-form-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(230px, 1fr)); gap: 12px 18px; }
.spark-form-item { display: flex; flex-direction: column; gap: 6px; }
.spark-form-item > label { font-size: 13px; color: #666; }
.spark-form-item :deep(.ant-switch) { align-self: flex-start; }
.spark-time-row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.spark-time-input { width: 78px; }
.spark-interval-input { width: 82px; }
.spark-message-item { margin-top: 14px; }
.spark-form-actions { margin-top: 12px; display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-wrap: wrap; }
.spark-hint { font-size: 12px; color: #888; line-height: 1.5; }
.spark-add-row { display: flex; flex-direction: column; gap: 6px; margin-bottom: 12px; }
.spark-mutual-box { border: 1px solid rgba(128,128,128,.2); border-radius: 8px; padding: 10px 12px; margin-bottom: 12px; display: flex; flex-direction: column; gap: 8px; }
.spark-mutual-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.spark-mutual-title { font-weight: 600; font-size: 14px; }
.spark-mutual-search-row { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.spark-mutual-search { flex: 1 1 220px; max-width: 360px; }
.spark-mutual-warning { font-size: 12px; color: #d48806; line-height: 1.5; word-break: break-word; }
.spark-mutual-empty { padding: 14px 0; font-size: 13px; }
.spark-mutual-list { display: flex; flex-direction: column; gap: 6px; max-height: 320px; overflow-y: auto; }
.spark-mutual-item { display: flex; align-items: center; gap: 10px; padding: 6px 4px; border-bottom: 1px solid rgba(128,128,128,.12); }
.spark-mutual-item:last-child { border-bottom: none; }
.spark-mutual-info { flex: 1 1 auto; min-width: 0; display: flex; flex-direction: column; gap: 1px; }
.spark-mutual-name { font-size: 14px; font-weight: 500; word-break: break-all; }
.spark-mutual-id { font-size: 12px; color: #888; word-break: break-all; }
.spark-search-row { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; }
.spark-search-input { max-width: 360px; }
.spark-search-row .spark-hint { white-space: nowrap; }
.spark-empty { padding: 30px 0; text-align: center; color: #888; }
.spark-target-list { display: flex; flex-direction: column; gap: 10px; }
.spark-target-item { border: 1px solid rgba(128,128,128,.2); border-radius: 8px; padding: 10px 12px; display: flex; flex-direction: column; gap: 7px; }
.spark-target-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
.spark-target-name { display: flex; align-items: center; gap: 6px; min-width: 0; }
.spark-friend-name { font-weight: 600; font-size: 15px; word-break: break-all; }
.spark-target-switch { display: flex; align-items: center; gap: 6px; }
.spark-target-meta { display: flex; flex-wrap: wrap; gap: 4px 14px; font-size: 12px; color: #777; word-break: break-word; }
.spark-target-error { font-size: 12px; color: #cf1322; word-break: break-word; }
.spark-target-actions { display: flex; gap: 8px; flex-wrap: wrap; }
@media (max-width: 726px) {
  .spark-page { padding: 6px; gap: 10px; }
  .spark-toolbar-left { flex-basis: 100%; }
  .spark-account-select { min-width: 0; }
  .spark-toolbar-actions { width: 100%; }
  .spark-toolbar-actions :deep(.ant-btn) { flex: 1 1 auto; }
  .spark-mutual-search { max-width: none; width: 100%; flex-basis: 100%; }
  .spark-search-row { flex-wrap: wrap; gap: 4px; }
  .spark-search-input { max-width: none; width: 100%; }
}
</style>
