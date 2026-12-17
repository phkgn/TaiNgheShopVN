/**
 * Reusable 3-level Vietnam administrative division picker:
 * Tỉnh/Thành phố -> Quận/Huyện -> Phường/Xã
 * Backed by /api/locations/* with client-side memory caching and legacy value compatibility.
 */
(function (global) {
  'use strict';

  const cache = {
    provinces: null,
    districts: new Map(),
    wards: new Map()
  };

  function normalizeText(value) {
    if (!value) return '';
    return String(value)
      .trim()
      .normalize('NFD')
      .replace(/[\u0300-\u036f]/g, '')
      .replace(/đ/g, 'd')
      .replace(/Đ/g, 'd')
      .toLowerCase()
      .replace(/^(thanh pho|tp\.?|tinh|quan|huyen|thi xa|phuong|xa|thi tran)\s+/i, '')
      .replace(/\s+/g, ' ')
      .trim();
  }

  function matchOption(items, targetName) {
    if (!targetName || !Array.isArray(items)) return null;
    const raw = String(targetName).trim().toLowerCase();
    const exact = items.find((x) => x.name.toLowerCase() === raw);
    if (exact) return exact;

    let normTarget = normalizeText(targetName);
    if (normTarget === 'hcm') normTarget = 'ho chi minh';
    if (normTarget === 'hn') normTarget = 'ha noi';

    return items.find((x) => normalizeText(x.name) === normTarget) || null;
  }

  async function fetchJson(url) {
    const res = await fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
    if (!res.ok) throw new Error('HTTP ' + res.status);
    return res.json();
  }

  async function getProvinces() {
    if (!cache.provinces) {
      cache.provinces = fetchJson('/api/locations/provinces').catch((err) => {
        cache.provinces = null;
        throw err;
      });
    }
    return cache.provinces;
  }

  async function getDistricts(provinceCode) {
    const key = String(provinceCode);
    if (!cache.districts.has(key)) {
      cache.districts.set(
        key,
        fetchJson('/api/locations/provinces/' + encodeURIComponent(key) + '/districts').catch((err) => {
          cache.districts.delete(key);
          throw err;
        })
      );
    }
    return cache.districts.get(key);
  }

  async function getWards(districtCode) {
    const key = String(districtCode);
    if (!cache.wards.has(key)) {
      cache.wards.set(
        key,
        fetchJson('/api/locations/districts/' + encodeURIComponent(key) + '/wards').catch((err) => {
          cache.wards.delete(key);
          throw err;
        })
      );
    }
    return cache.wards.get(key);
  }

  function fillSelect(selectEl, items, placeholder, selectedValue) {
    if (!selectEl) return null;
    selectEl.innerHTML = '';

    const emptyOpt = document.createElement('option');
    emptyOpt.value = '';
    emptyOpt.textContent = placeholder;
    selectEl.appendChild(emptyOpt);

    const matched = selectedValue ? matchOption(items, selectedValue) : null;

    for (const item of items) {
      const opt = document.createElement('option');
      opt.value = item.name;
      opt.textContent = item.name;
      opt.dataset.code = String(item.code);
      if (matched && matched.code === item.code) {
        opt.selected = true;
      }
      selectEl.appendChild(opt);
    }

    // Giữ nguyên giá trị cũ nếu địa chỉ legacy không khớp danh mục chuẩn
    if (selectedValue && !matched && String(selectedValue).trim() !== '') {
      const legacy = document.createElement('option');
      legacy.value = String(selectedValue).trim();
      legacy.textContent = String(selectedValue).trim();
      legacy.selected = true;
      selectEl.appendChild(legacy);
    }

    return matched;
  }

  function resetSelect(selectEl, placeholder, disabled) {
    if (!selectEl) return;
    selectEl.innerHTML = '';
    const emptyOpt = document.createElement('option');
    emptyOpt.value = '';
    emptyOpt.textContent = placeholder;
    selectEl.appendChild(emptyOpt);
    selectEl.disabled = Boolean(disabled);
  }

  function init(config) {
    const provinceEl = typeof config.provinceEl === 'string' ? document.querySelector(config.provinceEl) : config.provinceEl;
    const districtEl = typeof config.districtEl === 'string' ? document.querySelector(config.districtEl) : config.districtEl;
    const wardEl = typeof config.wardEl === 'string' ? document.querySelector(config.wardEl) : config.wardEl;
    if (!provinceEl || !districtEl || !wardEl) return null;

    const placeholders = {
      province: config.provincePlaceholder || 'Chọn Tỉnh / Thành phố',
      district: config.districtPlaceholder || 'Chọn Quận / Huyện',
      ward: config.wardPlaceholder || 'Chọn Phường / Xã'
    };

    const onChange = typeof config.onChange === 'function' ? config.onChange : function () {};

    function currentValues() {
      return {
        province: provinceEl.value || '',
        district: districtEl.value || '',
        ward: wardEl.value || ''
      };
    }

    async function loadWardsForSelectedDistrict(targetWard) {
      const selectedOpt = districtEl.selectedOptions[0];
      const code = selectedOpt && selectedOpt.dataset ? selectedOpt.dataset.code : '';
      if (!code) {
        if (targetWard) {
          fillSelect(wardEl, [], placeholders.ward, targetWard);
          wardEl.disabled = false;
        } else {
          resetSelect(wardEl, placeholders.ward, true);
        }
        return;
      }
      wardEl.disabled = true;
      try {
        const wards = await getWards(code);
        fillSelect(wardEl, wards, placeholders.ward, targetWard || '');
        wardEl.disabled = false;
      } catch (_) {
        fillSelect(wardEl, [], placeholders.ward, targetWard || '');
        wardEl.disabled = false;
      }
    }

    async function loadDistrictsForSelectedProvince(targetDistrict, targetWard) {
      const selectedOpt = provinceEl.selectedOptions[0];
      const code = selectedOpt && selectedOpt.dataset ? selectedOpt.dataset.code : '';
      if (!code) {
        if (targetDistrict) {
          fillSelect(districtEl, [], placeholders.district, targetDistrict);
          districtEl.disabled = false;
        } else {
          resetSelect(districtEl, placeholders.district, true);
        }
        if (targetWard) {
          fillSelect(wardEl, [], placeholders.ward, targetWard);
          wardEl.disabled = false;
        } else {
          resetSelect(wardEl, placeholders.ward, true);
        }
        return;
      }
      districtEl.disabled = true;
      resetSelect(wardEl, placeholders.ward, true);
      try {
        const districts = await getDistricts(code);
        fillSelect(districtEl, districts, placeholders.district, targetDistrict || '');
        districtEl.disabled = false;
        await loadWardsForSelectedDistrict(targetWard || '');
      } catch (_) {
        fillSelect(districtEl, [], placeholders.district, targetDistrict || '');
        districtEl.disabled = false;
      }
    }

    async function setValues(province, district, ward, triggerChange) {
      try {
        const provinces = await getProvinces();
        fillSelect(provinceEl, provinces, placeholders.province, province || '');
        provinceEl.disabled = false;
        await loadDistrictsForSelectedProvince(district || '', ward || '');
      } catch (_) {
        fillSelect(provinceEl, [], placeholders.province, province || '');
        provinceEl.disabled = false;
      }
      if (triggerChange !== false) {
        onChange(currentValues());
      }
    }

    provinceEl.addEventListener('change', async function () {
      await loadDistrictsForSelectedProvince('', '');
      onChange(currentValues());
    });

    districtEl.addEventListener('change', async function () {
      await loadWardsForSelectedDistrict('');
      onChange(currentValues());
    });

    wardEl.addEventListener('change', function () {
      onChange(currentValues());
    });

    // Initial hydration
    const initialProvince = config.initialProvince !== undefined ? config.initialProvince : (provinceEl.dataset.initial || '');
    const initialDistrict = config.initialDistrict !== undefined ? config.initialDistrict : (districtEl.dataset.initial || '');
    const initialWard = config.initialWard !== undefined ? config.initialWard : (wardEl.dataset.initial || '');

    setValues(initialProvince, initialDistrict, initialWard, true);

    return {
      setValues,
      getValues: currentValues
    };
  }

  global.VnLocationPicker = { init, getProvinces, getDistricts, getWards };
})(window);
