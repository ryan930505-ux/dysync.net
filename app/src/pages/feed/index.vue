<script lang="ts" setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import { message } from 'ant-design-vue';
import { useRoute, useRouter } from 'vue-router';
import { useApiStore } from '@/store';
import FeedPlayer from './FeedPlayer.vue';
import AuthorAutocomplete from '@/components/AuthorAutocomplete.vue';
import type { FeedItem } from './FeedPlayer.vue';

// 与后端 DouyinFeedSummaryDto 保持一致
interface FeedSummary {
  accounts: { id: string; name: string }[];
  total: number;
  favorite: number;
  collect: number;
  follow: number;
  followAuthors?: number;
  mix: number;
  series: number;
  authors: number;
}

interface CategoryCard {
  id: string;
  name: string;
  count: number;
  sampleVideoId?: string;
}

// 与后端 DouyinFeedAuthorDto 保持一致
interface FeedAuthor {
  authorId: string;
  name?: string;
  count: number;
  latestSyncTime?: string;
  latestCreateTime?: string;
  sampleVideoId?: string;
}

type VideoOrder = 'latest' | 'publish' | 'random';
type AuthorOrder = 'count' | 'latest' | 'name';
type HomeTab = 'authors' | 'videos';

const PAGE_SIZE = 30;
const AUTHOR_PAGE_SIZE = 36;
const VIDEO_ORDERS: { key: VideoOrder; label: string }[] = [
  { key: 'latest', label: '最近同步' },
  { key: 'publish', label: '最近更新' },
  { key: 'random', label: '随机' },
];
const AUTHOR_ORDERS: { key: AuthorOrder; label: string }[] = [
  { key: 'count', label: '视频最多' },
  { key: 'latest', label: '最近更新' },
  { key: 'name', label: '名称' },
];
const TYPE_LABELS: { key: keyof FeedSummary; label: string }[] = [
  { key: 'favorite', label: '喜欢' },
  { key: 'collect', label: '收藏' },
  { key: 'follow', label: '关注' },
  { key: 'mix', label: '合集' },
  { key: 'series', label: '短剧' },
];

const emptySummary = (): FeedSummary => ({
  accounts: [],
  total: 0,
  favorite: 0,
  collect: 0,
  follow: 0,
  mix: 0,
  series: 0,
  authors: 0,
});

const route = useRoute();
const router = useRouter();
const rootEl = ref<HTMLElement | null>(null);
const props = withDefaults(defineProps<{ embedded?: boolean; initialHomeTab?: HomeTab; initialType?: string }>(), {
  embedded: false,
  initialHomeTab: 'videos',
  initialType: '',
});
const emit = defineEmits<{ (e: 'summary-change', value: FeedSummary): void }>();

// 手机端走独立全屏页面（/me），需要自己提供返回入口；桌面端嵌在后台布局里
const standalone = computed(() => route.path === '/me');

interface CurrentAuthor {
  id: string;
  name?: string;
  // 这位博主的某一条视频，用来取头像
  sample?: string;
}

const queryValue = (value: unknown) => (Array.isArray(value) ? String(value[0] ?? '') : String(value ?? ''));

// 当前看的是哪位博主记在浏览器的历史记录里：后退键能回到博主列表，
// 地址本身不变，后台顶部的标签栏也就不会给每位博主各开一个标签。
// 直接打开带 author 参数的链接同样有效。
function readCurrentAuthor(): CurrentAuthor | null {
  const state = window.history.state?.feedAuthor;
  if (state?.id) return { id: String(state.id), name: state.name || undefined, sample: state.sample || undefined };
  const id = queryValue(route.query.author);
  return id ? { id, name: queryValue(route.query.name) || undefined } : null;
}

const currentAuthor = ref<CurrentAuthor | null>(readCurrentAuthor());
const authorId = computed(() => currentAuthor.value?.id || '');
const inProfile = computed(() => !!authorId.value);

function syncAuthorFromHistory() {
  currentAuthor.value = readCurrentAuthor();
}

const cookieId = ref('');
const summary = ref<FeedSummary>(emptySummary());
const homeTab = ref<HomeTab>(props.initialHomeTab === 'authors' ? 'authors' : 'videos');

// ===== 博主列表 =====
const authors = ref<FeedAuthor[]>([]);
const authorsTotal = ref(0);
const authorsPage = ref(0);
const authorsLoading = ref(false);
const authorsHasMore = ref(true);
const authorsError = ref('');
const authorOrder = ref<AuthorOrder>('latest');
const authorKeywordInput = ref('');
const authorKeyword = ref('');
let authorsVersion = 0;
let lastOpenedAuthorId = '';

// ===== 博主主页 =====
const profile = ref({ name: '', signature: '', douyinNo: '', enterprise: '', icon: '' });
const authorSummary = ref<FeedSummary>(emptySummary());

// ===== 视频列表（全部视频，或某位博主的视频） =====
const items = ref<FeedItem[]>([]);
const total = ref(0);
const pageIndex = ref(0);
const loading = ref(false);
const hasMore = ref(true);
const errorMessage = ref('');
const activeType = ref(props.initialType || '');
const order = ref<VideoOrder>('publish');
const seed = ref(newSeed());
const keywordInput = ref('');
const keyword = ref('');
let videosVersion = 0;

// 收藏夹 / 合集 / 关注博主的二级分类
const categoryCards = ref<CategoryCard[]>([]);
const categoryLoading = ref(false);
const selectedCollectionId = ref('');
const followAuthorCards = ref<FeedAuthor[]>([]);
const selectedFollowAuthorId = ref('');

const imageFailed = reactive<Record<string, boolean>>({});
const playerOpen = ref(false);
const playerIndex = ref(0);

// ===== 随机复习（持久化队列，记住上次看到的位置） =====
interface ReviewStatus {
  total: number; currentIndex: number; reviewedCount: number; currentVideoId?: string; positionSeconds?: number; cycle?: number;
}
const emptyReview = (): ReviewStatus => ({ total: 0, currentIndex: 0, reviewedCount: 0 });
const reviewStatus = ref<ReviewStatus>(emptyReview());
const reviewMode = ref(false);
const reviewItems = ref<FeedItem[]>([]);
const reviewTotal = ref(0);
const reviewHasMore = ref(false);
const reviewBaseOffset = ref(0);
const reviewStartTime = ref(0);
const reviewCursor = ref(0);
const reviewLoading = ref(false);
const reviewMoreLoading = ref(false);
const playerKey = ref(0);
let reviewSaveTimer: ReturnType<typeof setTimeout> | undefined;
let pendingReviewProgress: Record<string, any> | null = null;

const loadMoreRef = ref<HTMLElement | null>(null);
let observer: IntersectionObserver | null = null;
let keywordTimer: ReturnType<typeof setTimeout> | undefined;

const showAuthors = computed(() => !inProfile.value && homeTab.value === 'authors');
const scopeAuthorId = computed(() => authorId.value || selectedFollowAuthorId.value);
const subFilterKind = computed(() => {
  if (inProfile.value || homeTab.value !== 'videos') return '';
  return ['collect', 'mix', 'follow'].includes(activeType.value) ? activeType.value : '';
});
const subFilterVisible = computed(() => !!subFilterKind.value);
const reviewScopeLabel = computed(() => {
  if (inProfile.value) return authorName.value;
  if (selectedFollowAuthorId.value) {
    return followAuthorCards.value.find((x) => x.authorId === selectedFollowAuthorId.value)?.name || '当前博主';
  }
  if (selectedCollectionId.value) {
    return categoryCards.value.find((x) => x.id === selectedCollectionId.value)?.name || '当前文件夹';
  }
  const type = TYPE_LABELS.find((x) => x.key === activeType.value);
  return type?.label || '全部视频';
});

const accountName = computed(() => {
  if (!cookieId.value) return summary.value.accounts.length === 1 ? summary.value.accounts[0].name : '我的抖音';
  return summary.value.accounts.find((x) => x.id === cookieId.value)?.name || '我的抖音';
});

const authorName = computed(
  () => profile.value.name || currentAuthor.value?.name || items.value[0]?.author || '未知博主'
);

// 博主头像取自他的某一条视频：优先用列表带过来的，其次是已加载的第一条
const authorSampleId = computed(() => currentAuthor.value?.sample || items.value[0]?.id || '');

// 分类标签只显示有内容的；博主主页里如果只有一种分类就不显示这一行
const typeTabs = computed(() => {
  const source = inProfile.value ? authorSummary.value : summary.value;
  const tabs = TYPE_LABELS.map((x) => ({ key: x.key as string, label: x.label, count: source[x.key] as number })).filter(
    (x) => x.count > 0 || x.key === activeType.value
  );
  if (inProfile.value && tabs.length <= 1 && !activeType.value) return [];
  return [{ key: '', label: '全部', count: source.total }, ...tabs];
});

const hasVideoFilter = computed(() => !!keyword.value || !!activeType.value);

function newSeed() {
  return Math.floor(Math.random() * 2147483647);
}

const coverUrl = (videoId: string) => `/api/video/cover/${encodeURIComponent(videoId)}`;
const avatarUrl = (videoId: string) => `/api/video/avatar/${encodeURIComponent(videoId)}`;

async function loadSummary() {
  try {
    const res = await useApiStore().FeedSummary(cookieId.value || undefined);
    summary.value = { ...emptySummary(), ...res.data };
    emit('summary-change', summary.value);
  } catch (error) {
    console.error('加载视频统计失败：', error);
  }
}

// ===== 博主列表 =====
async function loadMoreAuthors() {
  if (authorsLoading.value || !authorsHasMore.value) return;

  const version = authorsVersion;
  authorsLoading.value = true;
  authorsError.value = '';
  try {
    const res = await useApiStore().FeedAuthors({
      cookieId: cookieId.value || undefined,
      keyword: authorKeyword.value || undefined,
      order: authorOrder.value,
      pageIndex: authorsPage.value + 1,
      pageSize: AUTHOR_PAGE_SIZE,
    });
    if (version !== authorsVersion) return;

    const page = (res.data?.data ?? []) as FeedAuthor[];
    const known = new Set(authors.value.map((x) => x.authorId));
    authors.value = [...authors.value, ...page.filter((x) => !known.has(x.authorId))];
    authorsPage.value += 1;
    authorsTotal.value = res.data?.total ?? authors.value.length;
    authorsHasMore.value = page.length > 0 && authorsPage.value * AUTHOR_PAGE_SIZE < authorsTotal.value;
  } catch (error: any) {
    if (version !== authorsVersion) return;
    authorsError.value = error?.message || error?.msg || '加载博主失败，请稍后重试';
  } finally {
    if (version === authorsVersion) {
      authorsLoading.value = false;
      fillViewport();
    }
  }
}

function reloadAuthors() {
  authorsVersion++;
  authors.value = [];
  authorsTotal.value = 0;
  authorsPage.value = 0;
  authorsHasMore.value = true;
  authorsLoading.value = false;
  authorsError.value = '';
  return loadMoreAuthors();
}

function selectAuthorOrder(next: AuthorOrder) {
  if (authorOrder.value === next) return;
  authorOrder.value = next;
  void reloadAuthors();
}

function openAuthor(author: { authorId?: string; name?: string; sampleVideoId?: string }) {
  if (!author.authorId) return;
  lastOpenedAuthorId = author.authorId;
  // 地址不变，只往历史记录里压一条带博主信息的记录（force 允许跳到同一个地址）
  router
    .push({
      path: route.path,
      query: route.query,
      force: true,
      state: {
        feedAuthor: { id: author.authorId, name: author.name || '', sample: author.sampleVideoId || '' },
      },
    })
    .then(syncAuthorFromHistory);
}

// ===== 视频列表 =====
async function loadMoreVideos() {
  if (loading.value || !hasMore.value) return;

  const version = videosVersion;
  loading.value = true;
  errorMessage.value = '';
  try {
    const res = await useApiStore().FeedList({
      type: activeType.value || undefined,
      cookieId: cookieId.value || undefined,
      authorId: scopeAuthorId.value || undefined,
      collectionId: selectedCollectionId.value || undefined,
      keyword: keyword.value || undefined,
      order: order.value,
      seed: seed.value,
      pageIndex: pageIndex.value + 1,
      pageSize: PAGE_SIZE,
    });
    if (version !== videosVersion) return;

    const page = (res.data?.data ?? []) as FeedItem[];
    // 翻页期间有新视频同步进来时，后面的页可能和已加载的重复
    const known = new Set(items.value.map((x) => x.id));
    items.value = [...items.value, ...page.filter((x) => !known.has(x.id))];
    pageIndex.value += 1;
    total.value = res.data?.total ?? items.value.length;
    hasMore.value = page.length > 0 && pageIndex.value * PAGE_SIZE < total.value;
  } catch (error: any) {
    if (version !== videosVersion) return;
    errorMessage.value = error?.message || error?.msg || '加载视频失败，请稍后重试';
  } finally {
    if (version === videosVersion) {
      loading.value = false;
      fillViewport();
    }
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
  return loadMoreVideos();
}

function resetSubSelection() {
  selectedCollectionId.value = '';
  selectedFollowAuthorId.value = '';
  categoryCards.value = [];
  followAuthorCards.value = [];
}

async function loadSubFilters() {
  const kind = subFilterKind.value;
  if (!kind) {
    resetSubSelection();
    return;
  }

  categoryLoading.value = true;
  try {
    if (kind === 'follow') {
      const res = await useApiStore().FeedAuthors({
        cookieId: cookieId.value || undefined,
        type: 'follow',
        order: 'count',
        pageIndex: 1,
        pageSize: 100,
      });
      followAuthorCards.value = (res.data?.data ?? []) as FeedAuthor[];
    } else {
      const res = await useApiStore().CollectionCards(cookieId.value || undefined, kind);
      categoryCards.value = (res.data ?? []) as CategoryCard[];
    }
  } catch (error) {
    console.error('加载二级分类失败：', error);
    categoryCards.value = [];
    followAuthorCards.value = [];
  } finally {
    categoryLoading.value = false;
  }
}

function selectCollection(id: string) {
  if (selectedCollectionId.value === id) return;
  selectedCollectionId.value = id;
  void reloadVideos();
  void loadReviewStatus();
}

function selectFollowAuthor(id: string) {
  if (selectedFollowAuthorId.value === id) return;
  selectedFollowAuthorId.value = id;
  void reloadVideos();
  void loadReviewStatus();
}

function selectType(type: string) {
  if (activeType.value === type) return;
  activeType.value = type;
  resetSubSelection();
  void loadSubFilters();
  void reloadVideos();
  void loadReviewStatus();
}

function selectVideoOrder(next: VideoOrder) {
  // 再点一次「随机」就是换一批
  if (order.value === next && next !== 'random') return;
  order.value = next;
  if (next === 'random') seed.value = newSeed();
  void reloadVideos();
}

function resetVideoFilters(nextOrder: VideoOrder) {
  activeType.value = '';
  keywordInput.value = '';
  keyword.value = '';
  order.value = nextOrder;
  resetSubSelection();
}

// ===== 通用 =====
function loadMore() {
  return showAuthors.value ? loadMoreAuthors() : loadMoreVideos();
}

// 宽屏上一页可能铺不满，这时底部的哨兵元素一直可见、不会再触发观察回调，需要主动接着加载
function fillViewport() {
  requestAnimationFrame(() => {
    const sentinel = loadMoreRef.value;
    if (!sentinel) return;
    if (sentinel.getBoundingClientRect().top < window.innerHeight + 400) void loadMore();
  });
}

function selectHomeTab(tab: HomeTab) {
  if (homeTab.value === tab) return;
  homeTab.value = tab;
  if (tab === 'videos') {
    resetVideoFilters('publish');
    void reloadVideos();
  } else if (authors.value.length === 0) {
    void reloadAuthors();
  }
}

watch(
  [() => props.initialHomeTab, () => props.initialType],
  ([nextHomeTab, nextType]) => {
    if (!props.embedded) return;
    const targetHome: HomeTab = nextHomeTab === 'authors' ? 'authors' : 'videos';
    const targetType = targetHome === 'videos' ? (nextType || '') : '';
    if (homeTab.value !== targetHome) {
      homeTab.value = targetHome;
      if (targetHome === 'videos') {
        resetVideoFilters('publish');
        activeType.value = targetType;
        void loadSubFilters();
        void reloadVideos();
        void loadReviewStatus();
      } else {
        videosVersion++;
        items.value = [];
        if (authors.value.length === 0) void reloadAuthors();
      }
      return;
    }
    if (targetHome === 'videos' && activeType.value !== targetType) {
      activeType.value = targetType;
      resetSubSelection();
      void loadSubFilters();
      void reloadVideos();
      void loadReviewStatus();
    }
  }
);

function onAccountChange() {
  resetSubSelection();
  void loadSummary();
  void reloadAuthors();
  void loadSubFilters();
  void loadReviewStatus();
  if (homeTab.value === 'videos') void reloadVideos();
}

function reviewScopeParams() {
  return {
    cookieId: cookieId.value || undefined,
    authorId: scopeAuthorId.value || undefined,
    type: activeType.value || undefined,
    collectionId: selectedCollectionId.value || undefined,
    keyword: keyword.value || undefined,
  };
}

async function loadReviewStatus() {
  try {
    const res = await useApiStore().ReviewStatus(reviewScopeParams());
    reviewStatus.value = { ...emptyReview(), ...(res.data || {}) };
  } catch (e) {
    console.error('加载复习进度失败：', e);
  }
}

function openPlayer(index: number) {
  reviewMode.value = false;
  playerIndex.value = index;
  playerOpen.value = true;
}

// 「刷视频」：随机复习。后端保存打乱后的队列和上次看到的位置，每次继续接着上次往下看，直到全部过完一轮
async function startShuffle(newCycle = false) {
  if (reviewLoading.value) return;
  // 复习范围始终跟随当前选择：全部视频、收藏夹/合集、关注博主或博主主页。
  reviewLoading.value = true;
  try {
    const res = await useApiStore().ReviewStart({ ...reviewScopeParams(), newCycle, limit: 30 });
    const data = res.data || {};
    if (!data.items?.length) {
      message.warning('这里还没有可以复习的视频');
      return;
    }
    reviewMode.value = true;
    reviewItems.value = data.items as FeedItem[];
    reviewTotal.value = data.total || reviewItems.value.length;
    reviewBaseOffset.value = data.startIndex || 0;
    reviewStartTime.value = data.startTime || 0;
    reviewHasMore.value = !!data.hasMore;
    reviewCursor.value = (data.startIndex || 0) + reviewItems.value.length;
    reviewStatus.value = {
      total: data.total || 0,
      currentIndex: data.currentIndex || 0,
      reviewedCount: data.reviewedCount || 0,
      currentVideoId: data.currentVideoId,
      positionSeconds: data.positionSeconds,
      cycle: data.cycle,
    };
    playerKey.value += 1;
    playerOpen.value = false;
    await nextTick();
    playerOpen.value = true;
    if (newCycle) message.success('已重新打乱，开始新一轮复习');
    else if ((data.startIndex || 0) > 0 || (data.startTime || 0) > 1) message.success(`继续上次复习：第 ${(data.startIndex || 0) + 1} / ${data.total} 条`);
  } catch (e: any) {
    message.error(e?.message || '开始随机复习失败');
  } finally {
    reviewLoading.value = false;
  }
}

async function loadReviewMore() {
  if (reviewMoreLoading.value || !reviewHasMore.value) return;
  reviewMoreLoading.value = true;
  try {
    const offset = reviewCursor.value;
    const res = await useApiStore().ReviewMore({ ...reviewScopeParams(), offset, limit: 30 });
    const data = res.data || {};
    const page = (data.items ?? []) as FeedItem[];
    const known = new Set(reviewItems.value.map((x) => x.id));
    reviewItems.value = [...reviewItems.value, ...page.filter((x) => !known.has(x.id))];
    reviewTotal.value = data.total || reviewTotal.value;
    reviewCursor.value = offset + page.length;
    reviewHasMore.value = !!data.hasMore && page.length > 0;
  } catch (e) {
    console.error('加载复习视频失败：', e);
  } finally {
    reviewMoreLoading.value = false;
  }
}

function onPlayerLoadMore() {
  if (reviewMode.value) void loadReviewMore();
  else void loadMoreVideos();
}

function flushReviewProgress() {
  if (reviewSaveTimer) {
    clearTimeout(reviewSaveTimer);
    reviewSaveTimer = undefined;
  }
  if (!pendingReviewProgress) return;
  const payload = pendingReviewProgress;
  pendingReviewProgress = null;
  reviewStatus.value = { ...reviewStatus.value, reviewedCount: payload.index, currentIndex: payload.index, currentVideoId: payload.videoId, positionSeconds: payload.positionSeconds };
  useApiStore().ReviewProgress(payload).catch(() => {});
}

function onPlayerProgress(payload: { videoId: string; index: number; time: number; duration: number }) {
  if (!reviewMode.value) return;
  const next = {
    ...reviewScopeParams(),
    videoId: payload.videoId,
    index: reviewBaseOffset.value + payload.index,
    positionSeconds: payload.time,
    durationSeconds: payload.duration,
  };
  // 切到下一条时先把上一条的播放位置存下来，再记录新位置
  if (pendingReviewProgress && (pendingReviewProgress.videoId !== next.videoId || pendingReviewProgress.index !== next.index)) {
    const previous = pendingReviewProgress;
    if (reviewSaveTimer) {
      clearTimeout(reviewSaveTimer);
      reviewSaveTimer = undefined;
    }
    useApiStore().ReviewProgress(previous).catch(() => {});
  }
  pendingReviewProgress = next;
  if (reviewSaveTimer) clearTimeout(reviewSaveTimer);
  reviewSaveTimer = setTimeout(flushReviewProgress, 600);
}

function onReviewCycleComplete() {
  // 新的一轮会重置进度，不再上报上一轮末尾的旧位置，避免请求乱序覆盖新一轮
  if (reviewSaveTimer) {
    clearTimeout(reviewSaveTimer);
    reviewSaveTimer = undefined;
  }
  pendingReviewProgress = null;
  message.success('这一轮全部过完了，已按发布时间重新排队，开始下一轮');
  void startShuffle(true);
}

function onPlayerClose(index: number) {
  flushReviewProgress();
  if (reviewMode.value) {
    reviewMode.value = false;
    playerOpen.value = false;
    void loadReviewStatus();
    return;
  }
  playerOpen.value = false;
  const item = items.value[index];
  if (!item || showAuthors.value) return;
  // 回到封面墙时定位到刚才看的那一条
  requestAnimationFrame(() => {
    document.getElementById(`feed-card-${item.id}`)?.scrollIntoView({ block: 'center' });
  });
}

function onPlayerDeleted(id: string) {
  reviewItems.value = reviewItems.value.filter((x) => x.id !== id);
  items.value = items.value.filter((x) => x.id !== id);
  total.value = Math.max(0, total.value - 1);
  reviewTotal.value = Math.max(0, reviewTotal.value - 1);
  void loadSummary();
}

function onPlayerAuthor(item: FeedItem) {
  reviewMode.value = false;
  playerOpen.value = false;
  // 已经在这位博主的主页里就不用再跳了
  if (!item.authorId || item.authorId === authorId.value) return;
  openAuthor({ authorId: item.authorId, name: item.author, sampleVideoId: item.id });
}

function goBack() {
  if (inProfile.value) {
    // 从列表点进来的直接后退；通过带 author 参数的链接进来的，去掉参数回到博主列表
    if (window.history.state?.feedAuthor) router.back();
    else router.replace({ path: route.path }).then(syncAuthorFromHistory);
    return;
  }
  router.push('/dashboard');
}

async function loadProfile(id: string) {
  profile.value = { name: '', signature: '', douyinNo: '', enterprise: '', icon: '' };
  authorSummary.value = emptySummary();
  try {
    const [profileRes, summaryRes] = await Promise.all([
      useApiStore().AuthorVideoProfile(id, currentAuthor.value?.name || ''),
      useApiStore().FeedSummary(cookieId.value || undefined, id),
    ]);
    // 等待期间可能已经切到别的博主
    if (id !== authorId.value) return;
    if (profileRes?.data) profile.value = { ...profile.value, ...profileRes.data };
    if (summaryRes?.data) authorSummary.value = { ...emptySummary(), ...summaryRes.data };
  } catch (error) {
    console.error('加载博主资料失败：', error);
  }
}

watch(
  authorId,
  (id, previous) => {
    playerOpen.value = false;
    if (id) {
      // 博主主页默认按本地同步时间倒序
      resetVideoFilters('publish');
      void loadProfile(id);
      void reloadVideos();
      void loadReviewStatus();
      nextTick(() => rootEl.value?.scrollIntoView({ block: 'start' }));
      return;
    }

    if (previous === undefined) return;
    // 从博主主页回到首页
    resetVideoFilters('publish');
    void loadReviewStatus();
    if (homeTab.value === 'videos') {
      void reloadVideos();
    } else {
      videosVersion++;
      items.value = [];
      if (authors.value.length === 0) void reloadAuthors();
      nextTick(() => {
        // 回到刚才点开的那位博主的位置；找不到（比如是直接打开链接进来的）就回到顶部
        const card = lastOpenedAuthorId ? document.getElementById(`feed-author-${lastOpenedAuthorId}`) : null;
        if (card) card.scrollIntoView({ block: 'center' });
        else rootEl.value?.scrollIntoView({ block: 'start' });
      });
    }
  },
  { immediate: true }
);

function debounceKeyword(apply: () => void) {
  if (keywordTimer) clearTimeout(keywordTimer);
  keywordTimer = setTimeout(apply, 350);
}

watch(keywordInput, (value) => {
  debounceKeyword(() => {
    const next = value.trim();
    if (next === keyword.value) return;
    keyword.value = next;
    void reloadVideos();
    void loadReviewStatus();
  });
});

watch(authorKeywordInput, (value) => {
  debounceKeyword(() => {
    const next = value.trim();
    if (next === authorKeyword.value) return;
    authorKeyword.value = next;
    void reloadAuthors();
  });
});

watch(loadMoreRef, (element) => {
  observer?.disconnect();
  if (element) observer?.observe(element);
});

onMounted(() => {
  observer = new IntersectionObserver(
    (entries) => {
      if (entries[0]?.isIntersecting) void loadMore();
    },
    { rootMargin: '400px 0px' }
  );
  if (loadMoreRef.value) observer.observe(loadMoreRef.value);
  // 浏览器前进/后退时，按历史记录里的信息切换博主主页和列表
  window.addEventListener('popstate', syncAuthorFromHistory);
  void loadSummary();
  void loadReviewStatus();
  if (!inProfile.value) {
    if (homeTab.value === 'videos') {
      void loadSubFilters();
      void reloadVideos();
    } else void loadMoreAuthors();
  }
});

onBeforeUnmount(() => {
  window.removeEventListener('popstate', syncAuthorFromHistory);
  observer?.disconnect();
  if (keywordTimer) clearTimeout(keywordTimer);
  flushReviewProgress();
});
</script>

<template>
  <main ref="rootEl" class="my-douyin" :class="{ standalone, 'profile-view': inProfile }">
    <!-- 固定顶部：账号资料、标签和筛选栏不随列表滚动 -->
    <div class="md-top">
      <!-- 博主主页的头部 -->
      <header v-if="inProfile" class="md-profile">
        <button type="button" class="md-profile-back" aria-label="返回博主列表" @click="goBack">
          <svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="m15 18-6-6 6-6" /></svg>
        </button>

        <div class="md-profile-avatar">
          <img
            v-if="authorSampleId && !imageFailed[`avatar-${authorSampleId}`]"
            :src="avatarUrl(authorSampleId)"
            :alt="authorName"
            referrerpolicy="no-referrer"
            @error="imageFailed[`avatar-${authorSampleId}`] = true"
          />
          <span v-else>{{ authorName.slice(0, 1) }}</span>
        </div>

        <div class="md-profile-main">
          <h1>
            {{ authorName }}
            <span v-if="profile.enterprise" class="md-profile-verified">{{ profile.enterprise }}</span>
          </h1>
          <p v-if="profile.signature" class="md-profile-signature">{{ profile.signature }}</p>
          <p class="md-profile-stats">
            <span><strong>{{ authorSummary.total || total }}</strong> 个本地视频</span>
            <span v-if="reviewStatus.total > 0">已复习 <strong>{{ reviewStatus.reviewedCount }}</strong> / {{ reviewStatus.total }}</span>
            <span v-if="profile.douyinNo">抖音号 {{ profile.douyinNo }}</span>
          </p>
        </div>

        <button
          type="button"
          class="md-profile-shuffle"
          :disabled="(total === 0 && !loading) || reviewLoading"
          :title="`按当前位置复习：${reviewScopeLabel}`"
          @click="startShuffle()"
        >
          <svg viewBox="0 0 24 24" width="18" height="18" fill="currentColor"><path d="M8 5.14v13.72a1 1 0 0 0 1.53.85l10.9-6.86a1 1 0 0 0 0-1.7L9.53 4.29A1 1 0 0 0 8 5.14z" /></svg>
          {{ reviewStatus.total > 0 && reviewStatus.reviewedCount < reviewStatus.total ? '继续复习' : '随机复习' }}
        </button>
      </header>

      <!-- 首页的头部 -->
      <header v-else class="md-profile">
        <button v-if="standalone" type="button" class="md-profile-back" aria-label="返回" @click="goBack">
          <svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="m15 18-6-6 6-6" /></svg>
        </button>

        <div class="md-profile-avatar"><span>{{ accountName.slice(0, 1) }}</span></div>

        <div class="md-profile-main">
          <h1>{{ accountName }}</h1>
          <p class="md-profile-stats">
            <span><strong>{{ summary.authors }}</strong> 位博主</span>
            <span><strong>{{ summary.total }}</strong> 个本地视频</span>
            <span v-if="reviewStatus.total > 0">已复习 <strong>{{ reviewStatus.reviewedCount }}</strong> / {{ reviewStatus.total }}</span>
          </p>
          <select v-if="summary.accounts.length > 1" v-model="cookieId" class="md-profile-account" aria-label="切换账号" @change="onAccountChange">
            <option value="">全部账号</option>
            <option v-for="account in summary.accounts" :key="account.id" :value="account.id">{{ account.name }}</option>
          </select>
        </div>

        <button
          type="button"
          class="md-profile-shuffle"
          :disabled="total === 0 || reviewLoading"
          :title="`按当前位置复习：${reviewScopeLabel}`"
          @click="startShuffle()"
        >
          <svg viewBox="0 0 24 24" width="18" height="18" fill="currentColor"><path d="M8 5.14v13.72a1 1 0 0 0 1.53.85l10.9-6.86a1 1 0 0 0 0-1.7L9.53 4.29A1 1 0 0 0 8 5.14z" /></svg>
          {{ reviewStatus.total > 0 && reviewStatus.reviewedCount < reviewStatus.total ? '继续复习' : '刷视频' }}
        </button>
      </header>

      <slot v-if="!inProfile" name="tabs" />

      <!-- 收藏夹 / 合集 / 关注博主的二级分类 -->
      <div v-if="subFilterVisible" class="md-subfilters" aria-label="二级分类">
        <button
          type="button"
          class="md-subchip"
          :class="{ active: subFilterKind === 'follow' ? !selectedFollowAuthorId : !selectedCollectionId }"
          @click="subFilterKind === 'follow' ? selectFollowAuthor('') : selectCollection('')"
        >
          全部
        </button>

        <template v-if="subFilterKind === 'follow'">
          <button
            v-for="author in followAuthorCards"
            :key="author.authorId"
            type="button"
            class="md-subchip md-subchip-author"
            :class="{ active: selectedFollowAuthorId === author.authorId }"
            :title="author.name || '未知博主'"
            @click="selectFollowAuthor(author.authorId)"
          >
            <img
              v-if="author.sampleVideoId && !imageFailed[`sub-avatar-${author.sampleVideoId}`]"
              :src="avatarUrl(author.sampleVideoId)"
              alt=""
              referrerpolicy="no-referrer"
              @error="imageFailed[`sub-avatar-${author.sampleVideoId}`] = true"
            />
            <span>{{ author.name || '未知博主' }}</span>
            <em>{{ author.count }}</em>
          </button>
        </template>

        <template v-else>
          <button
            v-for="cate in categoryCards"
            :key="cate.id"
            type="button"
            class="md-subchip"
            :class="{ active: selectedCollectionId === cate.id }"
            :title="cate.name"
            @click="selectCollection(cate.id)"
          >
            <span>{{ cate.name }}</span>
            <em>{{ cate.count }}</em>
          </button>
        </template>

        <span v-if="categoryLoading" class="md-subfilter-hint">加载分类…</span>
      </div>

      <!-- 首页：全部视频 / 博主（嵌入统一页签时由外层提供） -->
      <nav v-if="!inProfile && !embedded" class="md-tabs" role="tablist" aria-label="浏览方式">
        <button type="button" role="tab" class="md-tab" :class="{ active: homeTab === 'videos' }" :aria-selected="homeTab === 'videos'" @click="selectHomeTab('videos')">
          全部视频 <span>{{ summary.total }}</span>
        </button>
        <button type="button" role="tab" class="md-tab" :class="{ active: homeTab === 'authors' }" :aria-selected="homeTab === 'authors'" @click="selectHomeTab('authors')">
          博主 <span>{{ summary.authors }}</span>
        </button>
      </nav>

      <!-- 博主列表的排序与搜索 -->
      <div v-if="showAuthors" class="md-toolbar">
        <label class="md-search">
          <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
          <AuthorAutocomplete v-model:value="authorKeywordInput" :account-id="cookieId" placeholder="搜索博主" borderless />
        </label>
      </div>

      <!-- 视频列表的筛选栏 -->
      <template v-else>
        <div v-if="inProfile" class="md-profile-toolbar">
          <nav v-if="typeTabs.length > 0" class="md-types" aria-label="视频分类">
            <button v-for="tab in typeTabs" :key="tab.key" type="button" class="md-type" :class="{ active: activeType === tab.key }" @click="selectType(tab.key)">
              {{ tab.label }} <span>{{ tab.count }}</span>
            </button>
          </nav>
          <div class="md-profile-toolbar-side">
            <div class="md-orders" role="group" aria-label="排序方式">
              <button v-for="item in VIDEO_ORDERS" :key="item.key" type="button" class="md-order" :class="{ active: order === item.key }" @click="selectVideoOrder(item.key)">
                {{ item.label }}
              </button>
            </div>
            <label class="md-search">
              <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
              <input v-model="keywordInput" type="search" placeholder="搜索这位博主的视频" autocomplete="off" />
            </label>
          </div>
        </div>
        <template v-else>
          <nav v-if="!embedded && typeTabs.length > 0" class="md-types" aria-label="视频分类">
            <button v-for="tab in typeTabs" :key="tab.key" type="button" class="md-type" :class="{ active: activeType === tab.key }" @click="selectType(tab.key)">
              {{ tab.label }} <span>{{ tab.count }}</span>
            </button>
          </nav>
          <div class="md-toolbar">
            <label class="md-search">
              <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
              <AuthorAutocomplete v-model:value="keywordInput" :account-id="cookieId" placeholder="搜索标题或博主" borderless />
            </label>
          </div>
        </template>
      </template>
    </div>

    <!-- 可滚动列表区域 -->
    <div class="md-body">
      <!-- ===== 博主列表 ===== -->
      <template v-if="showAuthors">
        <section class="md-authors" aria-label="博主列表">
          <article
            v-for="author in authors"
            :id="`feed-author-${author.authorId}`"
            :key="author.authorId"
            class="md-author"
            role="button"
            tabindex="0"
            @click="openAuthor(author)"
            @keydown.enter="openAuthor(author)"
          >
            <img
              v-if="author.sampleVideoId && !imageFailed[`cover-${author.sampleVideoId}`]"
              class="md-author-cover"
              :src="coverUrl(author.sampleVideoId)"
              alt=""
              loading="lazy"
              referrerpolicy="no-referrer"
              @error="imageFailed[`cover-${author.sampleVideoId}`] = true"
            />
            <div class="md-author-info">
              <div class="md-author-avatar">
                <img
                  v-if="author.sampleVideoId && !imageFailed[`avatar-${author.sampleVideoId}`]"
                  :src="avatarUrl(author.sampleVideoId)"
                  alt=""
                  loading="lazy"
                  referrerpolicy="no-referrer"
                  @error="imageFailed[`avatar-${author.sampleVideoId}`] = true"
                />
                <span v-else>{{ (author.name || '博').slice(0, 1) }}</span>
              </div>
              <strong>{{ author.name || '未知博主' }}</strong>
              <span>{{ author.count }} 个视频</span>
            </div>
          </article>
        </section>

        <div v-if="authorsLoading && authors.length === 0" class="md-state">正在加载博主…</div>
        <div v-else-if="!authorsLoading && authors.length === 0 && !authorsError" class="md-state">
          <strong>{{ authorKeyword ? '没有找到这位博主' : '这里还没有可以播放的视频' }}</strong>
          <span>{{ authorKeyword ? '换个名字试试' : '同步任务把视频下载到本地后，博主会显示在这里' }}</span>
        </div>
        <div v-if="authorsError" class="md-state error">
          <span>{{ authorsError }}</span>
          <button type="button" @click="loadMoreAuthors">重试</button>
        </div>
        <div v-if="authors.length > 0" ref="loadMoreRef" class="md-load-more">
          <span v-if="authorsLoading">加载中…</span>
          <span v-else-if="!authorsHasMore">已显示全部 {{ authors.length }} 位博主</span>
        </div>
      </template>

      <!-- ===== 视频封面墙：全部视频，或某位博主的视频 ===== -->
      <template v-else>
        <section class="md-grid" aria-label="视频列表">
          <article
            v-for="(item, index) in items"
            :id="`feed-card-${item.id}`"
            :key="item.id"
            class="md-card"
            role="button"
            tabindex="0"
            @click="openPlayer(index)"
            @keydown.enter="openPlayer(index)"
          >
            <img
              v-if="!imageFailed[`cover-${item.id}`]"
              :src="coverUrl(item.id)"
              :alt="item.title || '视频封面'"
              loading="lazy"
              referrerpolicy="no-referrer"
              @error="imageFailed[`cover-${item.id}`] = true"
            />
            <div v-else class="md-card-placeholder" aria-hidden="true">
              <svg viewBox="0 0 24 24" width="34" height="34" fill="currentColor"><path d="M8 5.14v13.72a1 1 0 0 0 1.53.85l10.9-6.86a1 1 0 0 0 0-1.7L9.53 4.29A1 1 0 0 0 8 5.14z" /></svg>
            </div>

            <span v-if="!activeType && (item.typeNames?.length || item.typeName)" class="md-card-badge">{{ (item.typeNames?.length ? item.typeNames : [item.typeName]).join(' · ') }}</span>
            <div class="md-card-copy">
              <p>{{ item.title || '无标题' }}</p>
              <span v-if="!inProfile">@{{ item.author || '未知博主' }}</span>
            </div>
          </article>
        </section>

        <div v-if="loading && items.length === 0" class="md-state">正在加载视频…</div>
        <div v-else-if="!loading && items.length === 0 && !errorMessage" class="md-state">
          <strong>{{ hasVideoFilter ? '没有符合条件的视频' : '这里还没有可以播放的视频' }}</strong>
          <span>{{ hasVideoFilter ? '换个关键词或分类试试' : '同步任务把视频下载到本地后会显示在这里' }}</span>
        </div>
        <div v-if="errorMessage" class="md-state error">
          <span>{{ errorMessage }}</span>
          <button type="button" @click="loadMoreVideos">重试</button>
        </div>
        <div v-if="items.length > 0" ref="loadMoreRef" class="md-load-more">
          <span v-if="loading">加载中…</span>
          <span v-else-if="!hasMore">已显示全部 {{ items.length }} 个视频</span>
        </div>
      </template>
    </div>

    <FeedPlayer
      v-if="playerOpen && (reviewMode ? reviewItems.length : items.length)"
      :key="reviewMode ? 'review-' + playerKey : 'feed'"
      :items="reviewMode ? reviewItems : items"
      :start-index="reviewMode ? 0 : playerIndex"
      :total="reviewMode ? reviewTotal : total"
      :has-more="reviewMode ? reviewHasMore : hasMore"
      :start-time="reviewMode ? reviewStartTime : 0"
      :base-offset="reviewMode ? reviewBaseOffset : 0"
      :review-mode="reviewMode"
      @close="onPlayerClose"
      @load-more="onPlayerLoadMore"
      @author="onPlayerAuthor"
      @progress="onPlayerProgress"
      @cycle-complete="onReviewCycleComplete"
      @deleted="onPlayerDeleted"
    />
  </main>
</template>

<style scoped lang="less">
@import "./feed.less";
</style>
