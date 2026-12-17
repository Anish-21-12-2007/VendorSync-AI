import {scenarios,validate} from "./rules.mjs";
const $ = selector => document.querySelector(selector);
const route = location.pathname.slice(1) || "kyc";
const inspector = route === "inspector";
const scenario = scenarios[route];
const contents = $("#content");
document.querySelector('nav a[href="/'+route+'"]').setAttribute("aria-current","page");
$("#section").textContent = inspector ? "Operations / Live records" : "Supplier verification / " + (route === "kyc" ? "01" : "02");
$("h1").textContent = scenario?.title ?? "Live inspector";
$("#subtitle").textContent = scenario?.subtitle ?? "Review the current dossier and every test submission, including rejected attempts.";
const request = async (url, options={}) => {
  const reply = await fetch(url,{...options,headers:{"X-VendorSync-Site":"local"}});
  if (!reply.ok) throw Error("Check the local services and try again.");
  return reply.json();
};
const node = (tag,text,cls="") => {
  const el = document.createElement(tag);
  el.textContent = text;
  el.className = cls;
  return el;
};
if (!inspector) {
  contents.innerHTML = '<form class="box" novalidate><div class="heading"><h2>Registration details</h2><small>All fields required</small></div><div class="fields"></div><div id="error-banner" role="alert" hidden></div><div id="success-banner" role="status" hidden>Registration confirmed · <strong class="vendor-id-code"></strong></div><footer><span>Local submission only</span><button type="submit">Submit for verification →</button></footer></form>';
  const form = $("form");
  for (const [name,label,type,placeholder] of scenario.fields) {
    const field = node("div","",type==="file"?"upload":"");
    const title = node("label",label);
    title.htmlFor = name;
    const input = document.createElement(type==="select"?"select":"input");
    input.name = input.id = name;
    input.required = true;
    if (type==="select") {
      input.add(new Option("Select terms",""));
      for (const days of [15,30,45,60]) input.add(new Option("Net "+days,"net"+days));
    } else {
      input.type = type;
      input.placeholder = placeholder;
      if (type==="file") input.accept=".pdf";
    }
    field.append(title,input);
    $(".fields").append(field);
  }
  $("#details").innerHTML = '<h2>Verification checks</h2><ul><li>Tax and contact formats</li><li>Required supplier details</li><li>PDF uploads up to 10 MiB</li></ul><p>Use test data. Local records include submitted fields and filenames.</p>';
  form.addEventListener("submit",async event=>{
    event.preventDefault();
    const error=$("#error-banner"), success=$("#success-banner"), button=$("button");
    button.disabled=true;
    error.hidden=success.hidden=true;
    const data = new FormData(form);
    const rejection = validate(route,data);
    // Record invalid attempts too. The server independently checks every submission.
    try {
      const record = await request("/submit/"+route,{method:"POST",body:data});
      if (rejection || !record.passed) {
        error.textContent = record.message || rejection;
        error.hidden=false;
      } else {
        $(".vendor-id-code").textContent=record.code;
        success.hidden=false;
      }
      refresh();
    } catch (e) {error.textContent=e.message; error.hidden=false;}
    finally {button.disabled=false;}
  });
} else {
  $("#view").hidden=true;
  $("#details").innerHTML='<h2>Active dataset</h2><dl id="facts"></dl>';
  contents.innerHTML='<div class="box records"><div class="heading"><h2>Test submissions</h2><button class="secondary" id="clear">Clear Test Submissions</button></div><p>Clearing this log keeps supplier facts, learned rules and audit receipts.</p><div class="scroll"><table><thead><tr><th>Time</th><th>Scenario</th><th>Result</th><th>Confirmation &amp; files</th></tr></thead><tbody></tbody></table></div><p id="empty">No submissions yet. Run a form to see the results here.</p></div>';
  $("#clear").onclick=async()=>{
    try {await request("/clear",{method:"POST"}); await refresh();}
    catch(e) {$("#health").textContent=e.message;}
  };
}
function display(records,facts) {
  const table=$("tbody");
  table.replaceChildren();
  $("#empty").hidden=records.length>0;
  for (const record of records) {
    const row=document.createElement("tr");
    const status=node("td","");
    status.append(node("span",record.passed?"Accepted":"Rejected",record.passed?"pass":"fail"));
    const info=node("td",record.code||record.message);
    info.append(node("small",record.files.join(", ")));
    const details=node("details","");
    details.append(node("summary","Submitted fields"));
    for(const [key,val] of Object.entries(record.fields)) details.append(node("p",key+": "+val));
    info.append(details);
    row.append(node("td",new Date(record.time).toLocaleString()),node("td",record.scenario),status,info);
    table.append(row);
  }
  $("#facts").replaceChildren();
  for(const [key,value] of Object.entries(facts)) $("#facts").append(node("dt",key.replaceAll("_"," ")),node("dd",value));
}
let previous="", sequence=0;
async function refresh() {
  const id=++sequence;
  try {
    const state=await request("/state");
    if(id!==sequence) return;
    const {facts,records,mode}=state;
    $("#health").textContent="●  Connected";
    $("#health").className="online";
    $("#source").textContent=mode==="live_cloud"?"Hindsight Cloud":"Hindsight · Local mirror";
    $("#supplier").textContent=facts.legal_name||"Company name pending";
    $("#known").textContent=Object.keys(facts).length;
    $("#sent").textContent=records.filter(r=>r.passed).length;
    const current=JSON.stringify(state);
    if(inspector && current!==previous) display(records,facts);
    previous=current;
  } catch {$("#health").textContent="Service unavailable"; $("#health").className="";}
}
refresh();
setInterval(refresh,1800);

