<script setup lang="ts">
import { computed } from 'vue';
import { waveformPath } from '../modules/audio-studio/waveform';

const props = defineProps<{
  buffer?: AudioBuffer;
  offset: number;
  duration: number;
  width: number;
  start: number;
  viewportLeft: number;
  viewportRight: number;
}>();

// Render a little beyond the viewport so small scrolls can reuse the same path.
const padding = 128;
const left = computed(() => Math.max(0, Math.floor((props.viewportLeft - props.start) / padding) * padding - padding));
const right = computed(() => Math.min(Math.ceil(props.width), Math.ceil((props.viewportRight - props.start) / padding) * padding + padding));
const visibleWidth = computed(() => Math.max(0, right.value - left.value));
const path = computed(() => props.buffer && visibleWidth.value
  ? waveformPath(props.buffer, props.offset, props.duration, props.width, left.value, right.value)
  : '');
</script>

<template>
  <div class="waveform" aria-hidden="true">
    <svg v-if="path" :viewBox="`0 0 ${visibleWidth} 48`" preserveAspectRatio="none"
         :style="{ left: `${left}px`, width: `${visibleWidth}px` }">
      <path :d="path" vector-effect="non-scaling-stroke" />
    </svg>
  </div>
</template>

<style scoped>
.waveform { position: relative; flex: 1; min-height: 0; overflow: hidden; pointer-events: none; }
svg { position: absolute; top: 0; height: 100%; display: block; }
path { fill: #7edcc5; stroke: #7edcc5; stroke-width: .8px; }
</style>
