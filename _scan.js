
const fs=require('fs');
const buf=fs.readFileSync('D:/Project/Suwayomi/.packages/tkcode.arc/1.1.0/lib/net11.0/TKCode.Arc.dll');
const u16=[]; let cur='';
for(let i=0;i+1<buf.length;i+=2){
  const c=buf.readUInt16LE(i);
  if(c>=32&&c<127){cur+=String.fromCharCode(c);}else{if(cur.length>3)u16.push(cur);cur='';}
}
if(cur.length>3)u16.push(cur);
const uniq=[...new Set(u16)];
console.log(JSON.stringify(uniq.filter(s=>/^(IsConfirmed|IsHolding|ConfirmedLabel|HoldDuration|Label|Tone)$/.test(s))));
console.log("HOLD-RELATED:", JSON.stringify(uniq.filter(s=>/Hold/i.test(s) && s.length<60).slice(0,60)));
