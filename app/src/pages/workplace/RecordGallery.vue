<script lang="ts" setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import { Modal, message } from 'ant-design-vue';
import { useApiStore } from '@/store';
import FeedPlayer from '../feed/FeedPlayer.vue';
import type { FeedItem } from '../feed/FeedPlayer.vue';

interface FeedSummary {
  accounts: { id: string; name: string }[];
  total: number;
  favorite: number;
  collect: number;
  follow: number;
  mix: number;
  series: number;
}

interface CollectionCard {
  id: string;
  name: string;
  count: number;
  coverIds: string[];
}

type ViewTab = 'videos' | 'collections';
type PlayerMode = 'normal' | 'batch';

const PAGE_SIZE = 30;
const TYPE_TABS = [
  { key: '', label: '全部', count: 'total' },
  { key: 'favorite', label: '喜欢', count: 'favorite' },
  { key: 'collect', label: '收藏', count: 'collect' },
  { key: 'follow', label: '关注', count: 'follow' },
  { key: 'mix', label: '合集', count: 'mix' },
  { key: 'series', label: '短剧', count: 'series' },
] as const;

const emptySummary = (): FeedSummary => ({
  accounts: [], total: 0, favorite: 0, collect: 0, follow: 0, mix: 0, series: 0,
});

const api = useApiStore();
const rootEl = ref<HTMLElement | null>(null);
const loadMoreRef = ref<HTMLElement | null>(null);
const summary = ref<FeedSummary>(emptySummary());
const collections = ref<CollectionCard[]>([]);
const collectionsLoading = ref(false);
const cookieId = ref('');
const activeType = ref('');
const viewTab = ref<ViewTab>('videos');
const collectionId = ref('');
const collectionName = ref('');
const items = ref<FeedItem[]>([]);
const total = ref(0);
const pageIndex = ref(0);
const loading = ref(false);
const hasMore = ref(true);
const errorMessage = ref('');
const order = ref<'latest' | 'publish' | 'random'>('latest');
const seed = ref(Math.floor(Math.random() * 2147483647));
const keywordInput = ref('');
const keyword = ref('');
const manageMode = ref(false);
const selectedIds = ref<string[]>([]);
const playerOpen = ref(false);
const playerMode = ref<PlayerMode>('normal');
const playerIndex = ref(0);
const imageFailed = reactive<Record<string, boolean>>({});
let videosVersion = 0;
let observer: IntersectionObserver | null = null;
let keywordTimer: ReturnType<typeof setTimeout> | undefined;

const selectedItems = computed(() => items.value.filter((item) => selectedIds.value.includes(item.id)));
const allLoadedSelected = computed(() => items.value.length > 0 && items.value.every((item) => selectedIds.value.includes(item.id)));
const playerItems = computed(() => playerMode.value === 'batch' ? selectedItems.value : items.value);
const playerTotal = computed(() => playerMode.value === 'batch' ? selectedItems.value.length : total.value);
const playerHasMore = computed(() => playerMode.value === 'normal' && hasMore.value);
const coverUrl = (id: string) => `/api/video/cover/${encodeURIComponent(id)}`;

async function loadSummary() {
  try {
    const res = await api.FeedSummary(cookieId.value || undefined);
    summary.value = { ...emptySummary(), ...res.data };
  } catch (error) {
    console.error('加载同步记录统计失败：', error);
  }
}

async function loadCollections() {
  collectionsLoading.value = true;
  try {
    const res = await api.CollectionCards(cookieId.value || undefined);
    collections.value = Array.isArray(res.data) ? res.data : [];
  } catch (error) {
    console.error('加载收藏夹失败：', error);
    message.error('收藏夹加载失败，请稍后重试');
  } finally {
    collectionsLoading.value = false;
  }
}

async function loadMoreVideos() {
  if (loading.value || !hasMore.value) return;
  const version = videosVersion;
  loading.value = true;
  errorMessage.value = '';
  try {
    const res = await api.FeedList({
      type: activeType.value || undefined,
      cookieId: cookieId.value || undefined,
      collectionId: collectionId.value || undefined,
      keyword: keyword.value || undefined,
      order: order.value,
      seed: seed.value,
      pageIndex: pageIndex.value + 1,
      pageSize: PAGE_SIZE,
    });
    if (version !== videosVersion) return;
    const page = (res.data?.data ?? []) as FeedItem[];
    const known = new Set(items.value.map((x) => x.id));
    items.value = [...items.value, ...page.filter((x) => !known.has(x.id))];
    pageIndex.value += 1;
    total.value = res.data?.total ?? items.value.length;
    hasMore.value = page.length > 0 && pageIndex.value * PAGE_SIZE < total.value;
  } catch (error: any) {
    if (version === videosVersion) errorMessage.value = error?.message || error?.msg || '加载视频失败，请稍后重试';
  } finally {
    if (version === videosVersion) loading.value = false;
  }
}

function reloadVideos() {
  videosVersion++;
  items.value = [];
  total.value = 0;
  pageIndex.value = 0;
  hasMore.value = true;
  loading.value = false;
  errorMessage.value = '';
  selectedIds.value = [];
  playerOpen.value = false;
  return loadMoreVideos();
}

function refreshAll() {
  void loadSummary();
  void loadCollections();
  void reloadVideos();
}

function selectType(type: string) {
  activeType.value = type;
  collectionId.value = '';
  collectionName.value = '';
  viewTab.value = 'videos';
  void reloadVideos();
}

function selectView(tab: ViewTab) {
  viewTab.value = tab;
  playerOpen.value = false;
  if (tab === 'collections') void loadCollections();
}

function openCollection(card: CollectionCard) {
  activeType.value = 'collect';
  collectionId.value = card.id;
  collectionName.value = card.name;
  viewTab.value = 'videos';
  void reloadVideos();
  nextTick(() => rootEl.value?.scrollIntoView({ block: 'start', behavior: 'smooth' }));
}

function clearCollection() {
  collectionId.value = '';
  collectionName.value = '';
  void reloadVideos();
}

function onAccountChange() {
  collectionId.value = '';
  collectionName.value = '';
  refreshAll();
}

function changeOrder() {
  if (order.value === 'random') seed.value = Math.floor(Math.random() * 2147483647);
  void reloadVideos();
}

function toggleManage() {
  manageMode.value = !manageMode.value;
  if (!manageMode.value) selectedIds.value = [];
}

function isSelected(id: string) {
  return selectedIds.value.includes(id);
}

function toggleSelect(id: string) {
  selectedIds.value = isSelected(id) ? selectedIds.value.filter((x) => x !== id) : [...selectedIds.value, id];
}

function toggleSelectAllLoaded() {
  if (allLoadedSelected.value) {
    const loaded = new Set(items.value.map((x) => x.id));
    selectedIds.value = selectedIds.value.filter((id) => !loaded.has(id));
  } else {
    selectedIds.value = [...new Set([...selectedIds.value, ...items.value.map((x) => x.id)])];
  }
}

function openPlayer(index: number) {
  const item = items.value[index];
  if (!item) return;
  if (manageMode.value) {
    toggleSelect(item.id);
    return;
  }
  playerMode.value = 'normal';
  playerIndex.value = index;
  playerOpen.value = true;
}

function playSelected() {
  if (!selectedItems.value.length) return message.warning('请先勾选要查看的视频');
  playerMode.value = 'batch';
  playerIndex.value = 0;
  playerOpen.value = true;
}

function closePlayer() {
  playerOpen.value = false;
}

async function redownloadSelected() {
  if (!selectedIds.value.length) return message.warning('请先勾选视频');
  const count = selectedIds.value.length;
  try {
    const res = await api.ReDownViedos({ ids: selectedIds.value });
    if (res.code !== 0) throw new Error(res.message || '操作失败');
    message.success(`已移除 ${count} 条记录，下次同步时重新下载`);
    refreshAll();
  } catch (error: any) {
    message.error(error?.message || '重新下载设置失败');
  }
}

function deleteSelected() {
  if (!selectedIds.value.length) return message.warning('请先勾选视频');
  const ids = [...selectedIds.value];
  Modal.confirm({
    title: `永久删除选中的 ${ids.length} 条视频？`,
    content: '会删除本地视频文件和记录，并加入不再下载名单。此操作不可撤销。',
    okText: '永久删除',
    okType: 'danger',
    cancelText: '取消',
    async onOk() {
      const res = await api.BathRealDelete({ ids });
      if (res.code !== 0) throw new Error(res.message || '删除失败');
      message.success(`已永久删除 ${ids.length} 条视频`);
      manageMode.value = false;
      selectedIds.value = [];
      refreshAll();
    },
  });
}

watch(keywordInput, (value) => {
  if (keywordTimer) clearTimeout(keywordTimer);
  keywordTimer = setTimeout(() => {
    const next = value.trim();
    if (next === keyword.value) return;
    keyword.value = next;
    void reloadVideos();
  }, 350);
});

watch(loadMoreRef, (element) => {
  observer?.disconnect();
  if (element) observer?.observe(element);
});

onMounted(() => {
  observer = new IntersectionObserver((entries) => {
    if (entries[0]?.isIntersecting && viewTab.value === 'videos') void loadMoreVideos();
  }, { rootMargin: '500px 0px' });
  if (loadMoreRef.value) observer.observe(loadMoreRef.value);
  refreshAll();
});

onBeforeUnmount(() => {
  observer?.disconnect();
  if (keywordTimer) clearTimeout(keywordTimer);
});
</script>

<template>
  <main ref="rootEl" class="record-gallery">
    <header class="record-header">
      <nav class="record-types" aria-label="同步类型">
        <button
          v-for="tab in TYPE_TABS"
          :key="tab.key"
          type="button"
          :class="{ active: activeType === tab.key && !collectionId }"
          @click="selectType(tab.key)"
        >
          {{ tab.label }} <span>{{ summary[tab.count] }}</span>
        </button>
      </nav>
      <button type="button" class="manage-button" :class="{ active: manageMode }" @click="toggleManage">
        {{ manageMode ? '退出管理' : '批量管理' }}
      </button>
    </header>

    <div class="record-subbar">
      <nav class="view-tabs" aria-label="同步记录视图">
        <button type="button" :class="{ active: viewTab === 'collections' }" @click="selectView('collections')">收藏夹</button>
        <button type="button" :class="{ active: viewTab === 'videos' }" @click="selectView('videos')">视频</button>
      </nav>
      <div class="record-tools">
        <select v-if="summary.accounts.length > 1" v-model="cookieId" aria-label="抖音账号" @change="onAccountChange">
          <option value="">全部账号</option>
          <option v-for="account in summary.accounts" :key="account.id" :value="account.id">{{ account.name }}</option>
        </select>
        <select v-if="viewTab === 'videos'" v-model="order" aria-label="排序方式" @change="changeOrder">
          <option value="latest">最新同步</option>
          <option value="publish">最新发布</option>
          <option value="random">随机排序</option>
        </select>
        <label class="record-search">
          <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
          <input v-model="keywordInput" type="search" placeholder="搜索标题或博主" autocomplete="off" />
        </label>
      </div>
    </div>

    <div v-if="collectionId && viewTab === 'videos'" class="collection-filter">
      <span>收藏夹：{{ collectionName }}</span>
      <button type="button" aria-label="清除收藏夹筛选" @click="clearCollection">×</button>
    </div>

    <section v-if="viewTab === 'collections'" class="collection-grid" aria-label="收藏夹列表">
      <article v-for="card in collections" :key="card.id" class="collection-card" role="button" tabindex="0" @click="openCollection(card)" @keydown.enter="openCollection(card)">
        <header>
          <div><strong>{{ card.name }}</strong><span>共 {{ card.count }} 作品</span></div>
          <span class="collection-more">•••</span>
        </header>
        <div class="collection-covers">
          <template v-for="index in 6" :key="index">
            <img
              v-if="card.coverIds[index - 1] && !imageFailed[`collection-${card.coverIds[index - 1]}`]"
              :src="coverUrl(card.coverIds[index - 1])"
              alt=""
              loading="lazy"
              @error="imageFailed[`collection-${card.coverIds[index - 1]}`] = true"
            />
            <span v-else class="cover-placeholder">♪</span>
          </template>
        </div>
      </article>
      <div v-if="collectionsLoading" class="record-state">正在加载收藏夹…</div>
      <div v-else-if="collections.length === 0" class="record-state">暂无收藏夹，同步收藏视频后会显示在这里</div>
    </section>

    <template v-else>
      <section class="video-grid" aria-label="同步视频列表">
        <article
          v-for="(item, index) in items"
          :key="item.id"
          class="video-card"
          :class="{ selected: isSelected(item.id) }"
          role="button"
          tabindex="0"
          @click="openPlayer(index)"
          @keydown.enter="openPlayer(index)"
        >
          <div class="video-cover">
            <img
              v-if="!imageFailed[`cover-${item.id}`]"
              :src="coverUrl(item.id)"
              :alt="item.title || '视频封面'"
              loading="lazy"
              @error="imageFailed[`cover-${item.id}`] = true"
            />
            <span v-else class="video-placeholder">▶</span>
            <span v-if="item.typeName" class="video-badge">{{ item.typeName }}</span>
            <button
              v-if="manageMode"
              type="button"
              class="select-check"
              :class="{ checked: isSelected(item.id) }"
              :aria-label="isSelected(item.id) ? '取消选择' : '选择视频'"
              @click.stop="toggleSelect(item.id)"
            >{{ isSelected(item.id) ? '✓' : '' }}</button>
            <span v-else class="play-mark">▶</span>
          </div>
          <div class="video-info">
            <p>{{ item.title || '无标题' }}</p>
            <span>@{{ item.author || '未知博主' }}</span>
          </div>
        </article>
      </section>

      <div v-if="loading && items.length === 0" class="record-state">正在加载视频…</div>
      <div v-else-if="!loading && items.length === 0 && !errorMessage" class="record-state">
        {{ keyword ? '没有符合条件的视频，换个关键词试试' : '这里还没有可播放的视频' }}
      </div>
      <div v-if="errorMessage" class="record-state error">
        {{ errorMessage }} <button type="button" @click="loadMoreVideos">重试</button>
      </div>
      <div v-if="items.length > 0" ref="loadMoreRef" class="load-more">
        <span v-if="loading">加载中…</span>
        <span v-else-if="!hasMore">已显示全部 {{ items.length }} 个视频</span>
        <button v-else type="button" @click="loadMoreVideos">加载更多</button>
      </div>
    </template>

    <div v-if="manageMode" class="batch-bar">
      <label><input type="checkbox" :checked="allLoadedSelected" @change="toggleSelectAllLoaded" /> 全选已加载</label>
      <strong>已选 {{ selectedIds.length }} 项</strong>
      <span class="batch-spacer"></span>
      <button type="button" :disabled="!selectedIds.length" @click="playSelected">批量查看</button>
      <button type="button" :disabled="!selectedIds.length" @click="redownloadSelected">重新下载</button>
      <button type="button" class="danger" :disabled="!selectedIds.length" @click="deleteSelected">永久删除</button>
      <button type="button" @click="toggleManage">完成</button>
    </div>

    <FeedPlayer
      v-if="playerOpen && playerItems.length"
      :items="playerItems"
      :start-index="playerIndex"
      :total="playerTotal"
      :has-more="playerHasMore"
      @close="closePlayer"
      @load-more="loadMoreVideos"
    />
  </main>
</template>

<style scoped lang="less">
.record-gallery {
  min-height: 680px;
  padding: 20px clamp(12px, 2vw, 28px) 100px;
  color: #f1f2f6;
  border-radius: 16px;
  background: #161823;
}

.record-header,
.record-subbar,
.record-tools,
.record-types,
.view-tabs {
  display: flex;
  align-items: center;
}

.record-header { justify-content: space-between; gap: 16px; margin-bottom: 18px; }
.record-types { gap: 4px; flex-wrap: wrap; }
.record-types button,
.view-tabs button {
  padding: 8px 14px;
  color: #a7a9b3;
  border: 0;
  border-radius: 7px;
  background: transparent;
  cursor: pointer;
}
.record-types button { font-size: 16px; }
.record-types button span { margin-left: 4px; color: #777b88; font-size: 12px; }
.record-types button.active { color: #fff; box-shadow: inset 0 -2px #fe2c55; }
.record-types button:hover,
.view-tabs button:hover { color: #fff; background: rgba(255,255,255,.06); }

.manage-button {
  flex: 0 0 auto;
  padding: 7px 14px;
  color: #e8e9ee;
  border: 1px solid rgba(255,255,255,.13);
  border-radius: 7px;
  background: #2b2c38;
  cursor: pointer;
}
.manage-button.active { color: #fff; border-color: #fe2c55; background: rgba(254,44,85,.18); }

.record-subbar { justify-content: space-between; gap: 14px; margin-bottom: 18px; }
.view-tabs { gap: 8px; }
.view-tabs button { padding: 6px 13px; background: #292a35; }
.view-tabs button.active { color: #fe2c55; background: rgba(254,44,85,.13); }
.record-tools { justify-content: flex-end; gap: 10px; min-width: 0; }
.record-tools select,
.record-search {
  height: 34px;
  color: #c8cad3;
  border: 1px solid rgba(255,255,255,.09);
  border-radius: 7px;
  background: #22232e;
}
.record-tools select { padding: 0 9px; }
.record-search { display: flex; align-items: center; gap: 7px; width: min(280px, 30vw); padding: 0 10px; }
.record-search input { width: 100%; min-width: 0; color: #fff; border: 0; outline: 0; background: transparent; }
.record-search input::placeholder { color: #777b88; }

.collection-filter {
  display: inline-flex;
  align-items: center;
  gap: 10px;
  margin: 0 0 16px;
  padding: 6px 11px;
  color: #d9dbe4;
  border-radius: 7px;
  background: rgba(254,44,85,.13);
  font-size: 13px;
}
.collection-filter button { color: #fff; border: 0; background: transparent; cursor: pointer; font-size: 18px; }

.video-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(165px, 1fr));
  gap: 24px 18px;
}
.video-card { min-width: 0; cursor: pointer; }
.video-cover {
  position: relative;
  overflow: hidden;
  aspect-ratio: 3 / 4;
  border: 2px solid transparent;
  border-radius: 10px;
  background: #242631;
  transition: transform .18s ease, border-color .18s ease;
}
.video-card:hover .video-cover { transform: translateY(-3px); }
.video-card.selected .video-cover { border-color: #fe2c55; }
.video-cover img { width: 100%; height: 100%; object-fit: cover; }
.video-placeholder { display: grid; place-items: center; height: 100%; color: #686b79; font-size: 36px; }
.video-badge {
  position: absolute;
  top: 8px;
  right: 8px;
  padding: 3px 7px;
  border-radius: 5px;
  color: #fff;
  background: rgba(0,0,0,.6);
  font-size: 11px;
}
.play-mark {
  position: absolute;
  right: 9px;
  bottom: 8px;
  display: grid;
  place-items: center;
  width: 29px;
  height: 29px;
  color: #fff;
  border-radius: 50%;
  background: rgba(0,0,0,.48);
  opacity: 0;
  transition: opacity .15s;
}
.video-card:hover .play-mark { opacity: 1; }
.select-check {
  position: absolute;
  top: 9px;
  left: 9px;
  width: 25px;
  height: 25px;
  padding: 0;
  color: #fff;
  border: 2px solid rgba(255,255,255,.9);
  border-radius: 50%;
  background: rgba(0,0,0,.35);
  cursor: pointer;
  line-height: 19px;
}
.select-check.checked { border-color: #fe2c55; background: #fe2c55; }
.video-info { padding: 9px 2px 0; }
.video-info p {
  display: -webkit-box;
  min-height: 2.8em;
  margin: 0 0 5px;
  overflow: hidden;
  color: #f0f0f3;
  font-size: 14px;
  line-height: 1.4;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.video-info span { display: block; overflow: hidden; color: #898c99; font-size: 12px; text-overflow: ellipsis; white-space: nowrap; }

.collection-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(350px, 1fr));
  gap: 16px;
}
.collection-card {
  min-width: 0;
  padding: 15px;
  border: 1px solid rgba(255,255,255,.035);
  border-radius: 11px;
  background: #252631;
  cursor: pointer;
  transition: background .15s, transform .15s;
}
.collection-card:hover { transform: translateY(-2px); background: #2b2c39; }
.collection-card header { display: flex; justify-content: space-between; margin-bottom: 12px; }
.collection-card header div { display: flex; flex-direction: column; gap: 5px; min-width: 0; }
.collection-card strong { overflow: hidden; color: #f0f0f3; font-size: 15px; text-overflow: ellipsis; white-space: nowrap; }
.collection-card header span { color: #9295a2; font-size: 12px; }
.collection-more { letter-spacing: 2px; }
.collection-covers { display: grid; grid-template-columns: repeat(6, minmax(0, 1fr)); gap: 5px; }
.collection-covers img,
.cover-placeholder { width: 100%; aspect-ratio: 1 / 1.18; border-radius: 6px; object-fit: cover; }
.cover-placeholder { display: grid; place-items: center; color: #656875; background: #30313e; font-size: 21px; }

.record-state { grid-column: 1 / -1; padding: 70px 15px; color: #9295a2; text-align: center; }
.record-state.error { color: #ff8da3; }
.record-state button,
.load-more button { margin-left: 8px; color: #fff; border: 0; border-radius: 6px; background: #343642; cursor: pointer; padding: 6px 12px; }
.load-more { min-height: 55px; padding: 20px; color: #777b88; text-align: center; font-size: 13px; }

.batch-bar {
  position: sticky;
  z-index: 30;
  bottom: 14px;
  display: flex;
  align-items: center;
  gap: 12px;
  max-width: 940px;
  margin: 20px auto 0;
  padding: 12px 15px;
  color: #e6e7ec;
  border: 1px solid rgba(255,255,255,.14);
  border-radius: 12px;
  background: rgba(37,38,49,.96);
  box-shadow: 0 14px 40px rgba(0,0,0,.35);
  backdrop-filter: blur(14px);
}
.batch-bar label { white-space: nowrap; }
.batch-bar input { vertical-align: -2px; }
.batch-spacer { flex: 1; }
.batch-bar button { padding: 7px 12px; color: #f2f2f5; border: 0; border-radius: 6px; background: #3b3d4b; cursor: pointer; white-space: nowrap; }
.batch-bar button.danger { background: #d93856; }
.batch-bar button:disabled { opacity: .4; cursor: not-allowed; }

@media (max-width: 900px) {
  .record-header, .record-subbar { align-items: flex-start; flex-direction: column; }
  .manage-button { align-self: flex-end; margin-top: -48px; }
  .record-tools { width: 100%; justify-content: flex-start; flex-wrap: wrap; }
  .record-search { width: min(100%, 320px); }
  .video-grid { grid-template-columns: repeat(auto-fill, minmax(135px, 1fr)); gap: 18px 12px; }
  .collection-grid { grid-template-columns: 1fr; }
  .batch-bar { flex-wrap: wrap; gap: 8px; }
  .batch-spacer { display: none; }
}

@media (max-width: 520px) {
  .record-gallery { padding: 14px 10px 110px; }
  .record-types button { padding: 7px 9px; font-size: 14px; }
  .video-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .batch-bar button { padding: 7px 9px; font-size: 12px; }
}
</style>
