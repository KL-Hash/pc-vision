import { useEffect, useMemo, useState } from 'react'
import { Activity, Cpu, MemoryStick, HardDrive, Network, Monitor, RefreshCw, Wifi, Zap } from 'lucide-react'

type Metrics = {
 timestamp: string
 cpu: { usagePercent: number | null; logicalProcessors: number }
 memory: { totalBytes: number; usedBytes: number; availableBytes: number; usagePercent: number | null }
 network: Array<{name:string;ipv4?:string;gateway?:string;receivedBytesPerSec:number;sentBytesPerSec:number}>
 disks: Array<{name:string;label:string;totalBytes:number;freeBytes:number;usagePercent:number}>
 processes: Array<{pid:number;name:string;workingSetBytes:number;cpuPercent:number|null}>
 hardware: {cpuName?:string;gpus:Array<{name?:string;driverVersion?:string}>}
}
const API = 'http://127.0.0.1:5088'
const fmt = (n:number) => n >= 1024**3 ? `${(n/1024**3).toFixed(1)} GB` : n >= 1024**2 ? `${(n/1024**2).toFixed(1)} MB` : `${(n/1024).toFixed(1)} KB`
const speed = (n:number) => n >= 1024**2 ? `${(n/1024**2).toFixed(2)} MB/s` : `${(n/1024).toFixed(1)} KB/s`
function Spark({values}:{values:number[]}) {
 const max=Math.max(10,...values), pts=values.map((v,i)=>`${i*100/(Math.max(1,values.length-1))},${38-v/max*34}`).join(' ')
 return <svg viewBox="0 0 100 40" preserveAspectRatio="none" className="spark"><polyline points={pts} fill="none" stroke="#70e1c1" strokeWidth="1.8" vectorEffect="non-scaling-stroke"/></svg>
}
function Meter({value}:{value:number|null}) {
 const v=value??0
 return <div className="meter"><div style={{width:`${Math.max(0,Math.min(100,v))}%`}}/></div>
}
export default function App() {
 const [data,setData]=useState<Metrics|null>(null)
 const [error,setError]=useState('')
 const [history,setHistory]=useState<{cpu:number;mem:number;net:number}[]>([])
 const [updated,setUpdated]=useState('')
 useEffect(()=>{
  let live=true
  const poll=async()=>{
   try{
    const r=await fetch(`${API}/api/metrics`)
    if(!r.ok) throw new Error(`API ${r.status}`)
    const d:Metrics=await r.json()
    if(!live)return
    setData(d);setError('');setUpdated(new Date().toLocaleTimeString())
    setHistory(h=>[...h.slice(-59),{cpu:d.cpu.usagePercent??0,mem:d.memory.usagePercent??0,net:d.network.reduce((s,n)=>s+n.receivedBytesPerSec+n.sentBytesPerSec,0)}])
   }catch(e){if(live)setError('无法连接采集引擎。请先启动 PC Vision API（端口 5088）。')}
  }
  poll();const id=setInterval(poll,1000)
  return()=>{live=false;clearInterval(id)}
 },[])
 const net=useMemo(()=>data?.network.reduce((s,n)=>({down:s.down+n.receivedBytesPerSec,up:s.up+n.sentBytesPerSec}),{down:0,up:0})??{down:0,up:0},[data])
 const cpu=data?.cpu.usagePercent??null
 return <main className="shell">
  <header><div className="brand"><div className="logo"><Monitor size={22}/></div><div><b>PC VISION</b><small>COMPUTER SYSTEM OBSERVABILITY</small></div></div><div className="topright"><span className="live"><i/> LIVE MONITORING</span><span>{updated||'等待数据'}</span></div></header>
  <section className="intro"><div><div className="eyebrow">SYSTEM OVERVIEW / 01</div><h1>全景驾驶舱</h1><p>让计算机内部运行状态清晰可见。</p></div><div className="status"><span className="pulse"/>本机监控 <b>{data?'运行中':'连接中'}</b></div></section>
  {error&&<div className="error">{error}</div>}
  <section className="grid">
   <article className="panel hero"><div className="panelhead"><span><Cpu size={17}/> CPU</span><em>PROCESSOR</em></div><div className="big">{cpu==null?'—':`${cpu.toFixed(1)}%`}</div><div className="muted">{data?.hardware.cpuName??'正在识别处理器'}</div><Meter value={cpu}/><Spark values={history.map(x=>x.cpu)}/><div className="foot">逻辑处理器 <b>{data?.cpu.logicalProcessors??'—'}</b></div></article>
   <article className="panel hero"><div className="panelhead"><span><MemoryStick size={17}/> MEMORY</span><em>PHYSICAL RAM</em></div><div className="big">{data?`${data.memory.usagePercent?.toFixed(1)}%`:'—'}</div><div className="muted">{data?`${fmt(data.memory.usedBytes)} / ${fmt(data.memory.totalBytes)}`:'等待采集'}</div><Meter value={data?.memory.usagePercent??null}/><Spark values={history.map(x=>x.mem)}/><div className="foot">可用内存 <b>{data?fmt(data.memory.availableBytes):'—'}</b></div></article>
   <article className="panel"><div className="panelhead"><span><Zap size={17}/> GPU</span><em>GRAPHICS</em></div><div className="metrictext">{data?.hardware.gpus.length?data.hardware.gpus.map(g=>g.name).join(' / '):'未检测到显卡信息'}</div><div className="muted">第一阶段：硬件识别；利用率适配后续接入</div><div className="tag">INVENTORY ONLY</div></article>
   <article className="panel"><div className="panelhead"><span><HardDrive size={17}/> STORAGE</span><em>VOLUMES</em></div>{data?.disks.map(d=><div className="volume" key={d.name}><div><b>{d.name}</b><span>{d.usagePercent.toFixed(1)}%</span></div><Meter value={d.usagePercent}/><small>{fmt(d.totalBytes-d.freeBytes)} used / {fmt(d.totalBytes)} total</small></div>)??<div className="muted">等待采集</div>}</article>
   <article className="panel"><div className="panelhead"><span><Network size={17}/> NETWORK</span><em>INTERFACES</em></div><div className="netnums"><div><small>↓ DOWNLOAD</small><b>{speed(net.down)}</b></div><div><small>↑ UPLOAD</small><b>{speed(net.up)}</b></div></div><Spark values={history.map(x=>x.net)}/>{data?.network.slice(0,2).map(n=><div className="adapter" key={n.name}><b>{n.name}</b><span>{n.ipv4??'无 IPv4'} · GW {n.gateway??'—'}</span></div>)}</article>
   <article className="panel"><div className="panelhead"><span><Activity size={17}/> PROCESS</span><em>TOP MEMORY</em></div><div className="proc-list">{data?.processes.slice(0,7).map(p=><div className="proc" key={p.pid}><div><b>{p.name}</b><small>PID {p.pid}</small></div><span>{fmt(p.workingSetBytes)}</span></div>)??'等待采集'}</div></article>
  </section>
  <footer><span><Wifi size={13}/> LOCAL ONLY · 127.0.0.1</span><span><RefreshCw size={13}/> 1 SECOND REFRESH</span><span>PC VISION v0.1.0 · PHASE 1</span></footer>
 </main>
}
