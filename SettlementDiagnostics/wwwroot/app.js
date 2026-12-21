const $ = id => document.getElementById(id);
const today = new Date();
$('date').value = [today.getFullYear(), String(today.getMonth()+1).padStart(2,'0'), String(today.getDate()).padStart(2,'0')].join('-');
let lastScope;
let currentDiagnosis, selectedIssue, showAllComparisons=false;
let pendingPage=0, comparisonPage=0;
function pager(id,total,page,size,change){
  const root=$(id); root.replaceChildren();
  if(total<=size)return;
  const prev=el('button','','Previous'), next=el('button','','Next');
  prev.type=next.type='button'; prev.disabled=page===0; next.disabled=(page+1)*size>=total;
  prev.addEventListener('click',()=>change(page-1)); next.addEventListener('click',()=>change(page+1));
  root.append(prev,el('span','meta',(page*size+1)+'–'+Math.min((page+1)*size,total)+' of '+total),next);
}
function scope(){ return {estate:$('estate').value.trim(), merchant:$('merchant').value.trim(), date:$('date').value}; }
function el(tag, cls, value){ const e=document.createElement(tag); if(cls)e.className=cls; if(value!==undefined)e.textContent=value; return e; }
function source(id, data, meta){
  const root=$(id); root.replaceChildren();
  if(!data){root.append(el('p','meta','No record found')); return;}
  const metrics=el('div','metrics');
  for(const [label,value] of [['Fees',data.count.toLocaleString()],['Calculated value',Number(data.value).toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2})]]){
    const metric=el('div','metric'); metric.append(el('span','',label),el('strong','',value)); metrics.append(metric);
  }
  root.append(metrics,el('p','meta',meta),el('p','meta','Updated '+new Date(data.updatedAt).toLocaleString()));
}
function render(data){
  currentDiagnosis=data; selectedIssue=null; showAllComparisons=false; pendingPage=comparisonPage=0;
  $('mode').textContent=data.demo?'Demo data':'Live read-only';
  $('status').textContent=data.status; $('status').className='badge '+data.status;
  source('aggregate',data.evidence.aggregate,data.evidence.streamName+(data.evidence.eventType?' · '+data.evidence.eventType:''));
  source('readmodel',data.evidence.readModel,'Settlement projection');
  const b=data.evidence.breakdown;
  $('breakdown').hidden=!b;
  if(b){
    const root=$('fee-details'); root.replaceChildren();
    root.append(el('p','meta','Settlement '+b.settlementId+' · '+b.eventsPlayed+' events played'));
    const metrics=el('div','metrics');
    for(const [label,count,value] of [['Pending fees',b.pendingCount,b.pendingValue],['Settled fees',b.settledCount,b.settledValue]]){
      const metric=el('div','metric');
      metric.append(el('span','',label),el('strong','',count.toLocaleString()+' · '+Number(value).toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2})));
      metrics.append(metric);
    }
    root.append(metrics,el('p','meta','Processing started: '+(b.processingStarted?'Yes':'No')+' · Completed: '+(b.completed?'Yes':'No')));
  }
  renderPending(data);
  renderComparison(data);
  $('count').textContent=data.issues.length+' found';
  $('issues').replaceChildren();
  for(const issue of data.issues){
    const box=el('article','issue '+issue.severity);
    box.append(el('h3','',issue.title),el('p','',issue.detail));
    const rec=el('p','recommend'); rec.append(el('b','','Recommended action · '),document.createTextNode(issue.recommendation)); box.append(rec);
    const details=el('details','case-details');
    details.append(el('summary','','Inspect supporting data'));
    const evidence=data.evidence;
    details.append(el('p','meta','Stream: '+evidence.streamName));
    for(const [label,totals] of [['Aggregate',evidence.aggregate],['Read model',evidence.readModel]])
      details.append(el('p','',label+': '+(totals?totals.count+' fees · '+Number(totals.value).toLocaleString()+' value':'No record')));
    if(evidence.feeComparison && ['fee-row-mismatch','totals-mismatch'].includes(issue.code)){
      const inspect=el('button','','View fee comparisons'); inspect.type='button';
      inspect.addEventListener('click',()=>{showAllComparisons=false; comparisonPage=0; renderComparison(data); $('comparison-panel').scrollIntoView({behavior:'smooth'});});
      details.append(inspect);
    } else if((evidence.pendingAnalysis || []).length){
      const inspect=el('button','', 'View related fee cases'); inspect.type='button';
      inspect.addEventListener('click',()=>{selectedIssue=issue; pendingPage=0; renderPending(data); $('pending-panel').scrollIntoView({behavior:'smooth'});});
      details.append(inspect);
    }
    box.append(details); $('issues').append(box);
  }
  if(!data.issues.length)$('issues').append(el('p','clear','No discrepancies detected for this scope.'));
  $('actions').hidden=!(data.demo && data.issues.length && data.issues.every(i=>['totals-mismatch','fee-row-mismatch'].includes(i.code)));
  $('checked').textContent='Checked '+new Date(data.checkedAt).toLocaleString();
  $('results').hidden=false;
}
function renderComparison(data){
  const comparison=data.evidence.feeComparison;
  $('comparison-panel').hidden=!comparison;
  $('comparison-rows').replaceChildren();
  if(!comparison)return;
  const cases=comparison.cases.filter(c=>showAllComparisons || c.result!=='Match');
  $('comparison-summary').textContent=comparison.differences+' differences across '+comparison.total+' fees · SQL base table comparison';
  if(comparison.total>comparison.cases.length) $('comparison-summary').textContent+=' · First '+comparison.cases.length+' cases available, differences first';
  $('comparison-all').textContent=showAllComparisons?'Show differences':'Show all cases';
  for(const c of cases.slice(comparisonPage*50,(comparisonPage+1)*50)){
    const row=el('tr');
    const id=el('td'); id.append(el('div','',c.transactionId),el('small','',c.feeId));
    const stream=el('td');
    if(c.aggregate){
      const a=c.aggregate;
      stream.append(el('div','',(a.isSettled?'Settled':'Pending')+' · '+a.value),el('small','','Added '+new Date(a.addedAt).toLocaleString()));
      if(a.settledAt)stream.append(el('small','','Settled '+new Date(a.settledAt).toLocaleString()));
    }else stream.append(el('div','','No stream fee'));
    const sql=el('td','',c.sql?(c.sql.isSettled?'Settled':'Pending')+' · '+c.sql.calculatedValue:'No SQL row');
    row.append(id,stream,sql,el('td','',c.result)); $('comparison-rows').append(row);
  }
  if(!cases.length){const row=el('tr');const cell=el('td','','No differences in available fee comparisons.');cell.colSpan=4;row.append(cell);$('comparison-rows').append(row);}
  pager('comparison-pager',cases.length,comparisonPage,50,p=>{comparisonPage=p;renderComparison(data);});
}
$('comparison-all').addEventListener('click',()=>{showAllComparisons=!showAllComparisons;comparisonPage=0;if(currentDiagnosis)renderComparison(currentDiagnosis);});
function renderPending(data){
  const all=data.evidence.pendingAnalysis || [];
  const pending=all.filter(f=>!selectedIssue ||
    (selectedIssue.code==='transaction-settled'?f.state==='Transaction settled; settlement pending':
     selectedIssue.code==='aged-pending'?f.ageHours>=24:true));
  $('filter-bar').hidden=!selectedIssue;
  $('filter-label').textContent=selectedIssue?'Scenario: '+selectedIssue.title:'';
  $('pending-panel').hidden=!pending.length;
  $('pending-rows').replaceChildren();
  $('pending-summary').textContent=pending.length+' pending fees · Transaction evidence is checked for up to 50 transactions, with a 2,000-event limit per stream.';
  for(const fee of pending.slice(pendingPage*25,(pendingPage+1)*25)){
    const row=el('tr');
    const id=el('td'); id.append(el('div','',fee.transactionId),el('small','',fee.feeId));
    const age=el('td'); age.append(el('div','',fee.ageHours.toFixed(1)+' hours'),el('small','',fee.dueDate?'Due '+new Date(fee.dueDate).toLocaleDateString():'Due date unknown'));
    const reason=el('td'); reason.append(el('strong','',fee.state),el('div','',fee.nextStep));
    const details=el('details','case-details'); details.append(el('summary','','View evidence'));
    details.append(el('p','meta',fee.transactionHistoryComplete===true?'Transaction history checked':fee.transactionHistoryComplete===false?'Transaction history incomplete':'Transaction history unavailable'));
    for(const event of fee.events || []){
      const item=el('div','evidence-event');
      item.append(el('strong','',event.source+' · '+event.type),el('div','meta',new Date(event.timestamp).toLocaleString()));
      if(event.settlementId)item.append(el('div','meta','Settlement '+event.settlementId));
      if(event.value!==null && event.value!==undefined)item.append(el('div','meta','Value '+event.value));
      if(event.dueDate)item.append(el('div','meta','Due '+new Date(event.dueDate).toLocaleString()));
      details.append(item);
    }
    const p=fee.projection;
    details.append(el('p','meta',fee.projectionAvailable===false?'SQL fee details unavailable':
      p?'SQL fee row · '+(p.isSettled?'Settled':'Pending')+' · Value '+p.calculatedValue:'SQL fee row not found'));
    reason.append(details);
    row.append(id,el('td','',Number(fee.value).toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2})),age,reason);
    $('pending-rows').append(row);
  }
  pager('pending-pager',pending.length,pendingPage,25,p=>{pendingPage=p;renderPending(data);});
}
$('clear-filter').addEventListener('click',()=>{selectedIssue=null;pendingPage=0; if(currentDiagnosis)renderPending(currentDiagnosis);});
async function request(url, options){
  $('error').hidden=true; $('run').disabled=true; $('repair').disabled=true;
  try{
    const response=await fetch(url,options);
    if(!response.ok) throw new Error('Diagnostic request failed ('+response.status+'). Check configuration and source availability.');
    render(await response.json());
    return true;
  }catch(error){ $('error').textContent=error.message; $('error').hidden=false; $('results').hidden=true; return false; }
  finally{$('run').disabled=false; $('repair').disabled=false;}
}
$('scope').addEventListener('submit',async event=>{
  event.preventDefault(); const current=scope();
  if(await request('/api/diagnostics?'+new URLSearchParams(current))) lastScope=current;
});
$('repair').addEventListener('click',async()=>{
  if(!lastScope)return;
  await request('/api/demo/repair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(lastScope)});
});
$('scope').requestSubmit();
