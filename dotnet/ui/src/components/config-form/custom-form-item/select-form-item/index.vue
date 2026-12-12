<script lang="js" setup>
import { computed, inject, onMounted, ref, useAttrs, watch } from 'vue';
import { useFormItem } from 'element-plus';
import { first, isNil } from 'lodash-es';

const props = defineProps({
  modelValue: {
    type: [String, Number, Boolean, Object, Array],
    default: '',
  },
  options: {
    type: Array,
    default: () => [],
  },
  // 动态选项的加载方法名，见 app-design.vue 的 optionLoaders
  optionsFrom: {
    type: String,
    default: '',
  },
  desc: {
    type: String,
    default: '',
  },
});

const emit = defineEmits(['update:modelValue']);
const attrs = useAttrs();
const optionLoaders = inject('optionLoaders', {});
const loadedOptions = ref([]);
const allOptions = computed(() =>
  props.optionsFrom ? loadedOptions.value : props.options,
);

const { formItem } = useFormItem();
const modelValue = computed({
  get: () => {
    return props.modelValue;
  },
  set: (value) => {
    emit('update:modelValue', value);
  },
});

// Only an unset field starts at the first option. A value that is not an option stays: a typed-in model or address,
// ${global.x}, or the array of a multiple select.
function initValue() {
  const isUnset = isNil(props.modelValue) || props.modelValue === '';
  const isOption = props.options.some(
    (item) => item.value === props.modelValue,
  );
  if (!isUnset || isOption || attrs.multiple || !props.options.length) return;
  modelValue.value = first(props.options).value;
}

async function loadOptions() {
  if (!props.optionsFrom) return;
  try {
    loadedOptions.value = await optionLoaders[props.optionsFrom]();
  } catch (error) {
    // Keeps the options loaded before; a failed request has already been reported by the request layer.
    console.error(error);
  }
}

watch(
  () => props.modelValue,
  () => {
    formItem?.validate?.('change');
  },
);

onMounted(() => {
  initValue();
  loadOptions();
});
</script>

<template>
  <div class="relative w-full">
    <div>
      <el-select
        v-model="modelValue"
        v-bind="$attrs"
        @visible-change="(visible) => visible && loadOptions()"
      >
        <el-option
          v-for="item in allOptions"
          :key="item.value"
          :label="item.label"
          :value="item.value"
        />
      </el-select>
    </div>
    <div v-if="props.desc">
      <el-text size="small" type="info">
        {{ props.desc }}
      </el-text>
    </div>
  </div>
</template>
