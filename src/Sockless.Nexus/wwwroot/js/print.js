// A button with data-print opens the print dialog of the browser, which can save as PDF too.
document.addEventListener('click', event => {
  if (event.target.closest?.('[data-print]')) print();
});
