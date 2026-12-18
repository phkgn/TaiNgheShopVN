// Shared jQuery Unobtrusive adapter cho VnPhoneAttribute (data-val-vnphone)
// để FE (sổ địa chỉ + checkout) khớp đúng rule server VnPhone: 10-11 chữ số, bắt đầu bằng 0.
(function () {
  if (!window.jQuery || !jQuery.validator) return;
  jQuery.validator.addMethod('vnphone', function (value, element) {
    if (this.optional(element)) return true;
    var digits = String(value || '').replace(/\D/g, '');
    return (digits.length === 10 || digits.length === 11) && digits.charAt(0) === '0';
  });
  if (jQuery.validator.unobtrusive && jQuery.validator.unobtrusive.adapters) {
    jQuery.validator.unobtrusive.adapters.addBool('vnphone');
  }
})();
