const menu = document.querySelector(".menu");
const links = document.getElementById("site-links");
menu.hidden = false;

function closeMenu() {
  menu.setAttribute("aria-expanded", "false");
}

menu.addEventListener("click", () => {
  menu.setAttribute("aria-expanded", menu.getAttribute("aria-expanded") !== "true");
});

document.addEventListener("click", event => {
  if (!menu.contains(event.target)) closeMenu();
});
document.addEventListener("focusin", event => {
  if (!menu.contains(event.target) && !links.contains(event.target)) closeMenu();
});
document.addEventListener("keydown", event => {
  if (event.key === "Escape" && menu.getAttribute("aria-expanded") === "true") {
    closeMenu();
    menu.focus();
  }
});
